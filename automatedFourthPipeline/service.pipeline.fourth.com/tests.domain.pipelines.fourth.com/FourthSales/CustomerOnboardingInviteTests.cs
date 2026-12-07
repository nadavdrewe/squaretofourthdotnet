using System;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Models;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class CustomerOnboardingInviteTests
    {
        [Test]
        public async Task GeneratedInvite_RequiresMatchingLinkAndCode_OnBothSteps()
        {
            await using var db = NewContext();
            var admin = new CustomerOnboardingInvitesController(db);
            var modelA = await Create(admin, "Test A");
            var modelB = await Create(admin, "Test B");
            Assert.That(modelA.InviteLinkId, Has.Length.EqualTo(32).And.Not.EqualTo(modelB.InviteLinkId));

            var publicSetup = PublicController(db);
            var entry = (ViewResult)publicSetup.Index(modelA.InviteLinkId);
            Assert.That(((PublicOnboardingInputModel)entry.Model).InviteLinkId, Is.EqualTo(modelA.InviteLinkId));
            var valid = (ViewResult)await publicSetup.ValidatePhrase(new PublicOnboardingInputModel
            {
                InviteLinkId = modelA.InviteLinkId, SetupKey = " " + modelA.Phrase.ToUpperInvariant() + " "
            });
            Assert.That(valid.ViewName, Is.EqualTo("Details"));
            Assert.That(((PublicOnboardingInputModel)valid.Model).ClientName, Is.EqualTo("Test A"));

            foreach (var linkId in new[] { modelB.InviteLinkId, null, "invalid" })
            {
                var input = new PublicOnboardingInputModel
                {
                    InviteLinkId = linkId, SetupKey = modelA.Phrase,
                    ClientName = "Test A", Email = "owner@example.com"
                };
                var validation = PublicController(db);
                Assert.That(((ViewResult)await validation.ValidatePhrase(input)).ViewName, Is.EqualTo("Index"));
                var redemption = PublicController(db);
                Assert.That(await redemption.Index(input), Is.TypeOf<ViewResult>());
                Assert.That(redemption.ModelState.IsValid, Is.False);
            }

            var wrongEmail = PublicController(db);
            Assert.That(await wrongEmail.Index(new PublicOnboardingInputModel
            {
                InviteLinkId = modelA.InviteLinkId, SetupKey = modelA.Phrase,
                ClientName = "Test A", Email = "other@example.com"
            }), Is.TypeOf<ViewResult>());
            Assert.That(wrongEmail.ModelState.IsValid, Is.False);
            Assert.That(await db.Brands.CountAsync(), Is.Zero);
        }

        [TestCase("revoked")]
        [TestCase("expired")]
        [TestCase("used")]
        public async Task LinkedCode_CannotOpenUnavailableInvite(string status)
        {
            await using var db = NewContext();
            var issued = await Create(new CustomerOnboardingInvitesController(db), "Test");
            var stored = await db.CustomerOnboardingInvites.SingleAsync();
            if (status == "revoked") stored.Active = false;
            if (status == "expired") stored.ExpiresAtUTC = DateTime.UtcNow.AddDays(-1);
            if (status == "used") stored.UseCount = stored.MaxUses;
            await db.SaveChangesAsync();
            var result = (ViewResult)await PublicController(db).ValidatePhrase(new PublicOnboardingInputModel
            {
                InviteLinkId = issued.InviteLinkId, SetupKey = issued.Phrase
            });
            Assert.That(result.ViewName, Is.EqualTo("Index"));
        }

        private static FourthPipelineContext NewContext() => new(
            new DbContextOptionsBuilder<FourthPipelineContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static OnboardingController PublicController(FourthPipelineContext db) =>
            new(db, null, Options.Create(new PublicOnboardingOptions { Enabled = true }), null, null);

        private static async Task<CustomerOnboardingInviteCreatedViewModel> Create(
            CustomerOnboardingInvitesController admin, string name)
        {
            var result = (ViewResult)await admin.Create(new CustomerOnboardingInviteInputModel
            {
                CustomerName = name, Email = "owner@example.com", ExpiresAtUTC = DateTime.UtcNow.AddDays(3)
            });
            Assert.That(result.ViewName, Is.EqualTo("Created"));
            return (CustomerOnboardingInviteCreatedViewModel)result.Model;
        }

        [Test]
        public async Task SignupInviteRejectsShortExpiryAndDefaultsToFourteenDays()
        {
            await using var db = NewContext();
            var controller = new CustomerOnboardingInvitesController(db);
            var shortExpiry = (ViewResult)await controller.Create(new CustomerOnboardingInviteInputModel
            {
                CustomerName = "Short", ExpiresAtUTC = DateTime.UtcNow.AddHours(47)
            });
            Assert.That(shortExpiry.ViewName, Is.Not.EqualTo("Created"));
            Assert.That(await db.CustomerOnboardingInvites.CountAsync(), Is.Zero);
            var result = (ViewResult)await new CustomerOnboardingInvitesController(db).Create(new CustomerOnboardingInviteInputModel
            {
                CustomerName = "Default"
            });
            var saved = await db.CustomerOnboardingInvites.SingleAsync();
            Assert.That(saved.ExpiresAtUTC - saved.WhenCreatedUTC, Is.EqualTo(TimeSpan.FromDays(14)));
            Assert.That(((CustomerOnboardingInviteCreatedViewModel)result.Model).ExpiresAtUTC, Is.EqualTo(saved.ExpiresAtUTC));
        }
    }
}
