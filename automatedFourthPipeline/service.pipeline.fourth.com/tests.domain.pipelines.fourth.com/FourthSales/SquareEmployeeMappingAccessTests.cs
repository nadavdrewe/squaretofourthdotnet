using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Mappings;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fourth.com;
using Shouldly;
using web.pipeline.fourth.com.Controllers.Configs;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareEmployeeMappingAccessTests
    {
        [Test]
        public async Task ScopesEveryActionAndPreservesConfirmedIdentityAndCreationDate()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            var created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            for (var id = 1; id <= 4; id++)
            {
                db.Brands.Add(new Brand { Id = id, Name = $"Brand {id}" });
                db.Stores.Add(new Store { Id = id, Name = $"Store {id}", BrandId = id });
                db.StoreIntegrations.Add(new StoreIntegration { Id = id, StoreId = id,
                    IntegrationType = id == 4 ? IntegrationTypes.RevelToFourthPosSales : IntegrationTypes.SquareToFourthPosSales });
                db.SquareEmployeeMappings.Add(new SquareEmployeeMapping { Id = id, StoreIntegrationId = id,
                    Active = true, SquareTeamMemberId = "member", FourthEmployeeNumber = "00017", WhenCreatedUTC = created });
            }
            db.ClientAccesses.AddRange(
                new ClientAccess { BrandId = 1, UserId = "user", Email = "owner@example.invalid", IsOwner = true },
                new ClientAccess { BrandId = 2, UserId = "user", Email = "owner@example.invalid", IsOwner = false },
                new ClientAccess { BrandId = 3, UserId = "user", Email = "owner@example.invalid", IsOwner = true, Active = false },
                new ClientAccess { BrandId = 4, UserId = "user", Email = "owner@example.invalid", IsOwner = true });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            SquareEmployeeMappingsController Controller(bool admin = false)
            {
                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "user") };
                if (admin) claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
                return new(db, new ClientAccessService(db))
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
                        { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } }
                };
            }

            var owner = Controller();
            ((IEnumerable<SquareEmployeeMapping>)((ViewResult)await owner.Index()).Model).Select(x => x.Id).ShouldBe(new[] { 1 });
            ((IEnumerable<SquareEmployeeMapping>)((ViewResult)await Controller(admin: true).Index()).Model)
                .Select(x => x.Id).ShouldBe(new[] { 1, 2, 3 });
            var create = (ViewResult)await owner.Create((int?)null);
            ((SelectList)create.ViewData["StoreIntegrationId"]).Select(x => x.Value).ShouldBe(new[] { "1" });
            foreach (var id in new[] { 2, 3, 4 })
            {
                (await owner.Details(id)).ShouldBeOfType<NotFoundResult>();
                (await owner.Edit(id)).ShouldBeOfType<NotFoundResult>();
                (await owner.Delete(id)).ShouldBeOfType<NotFoundResult>();
                (await owner.DeleteConfirmed(id)).ShouldBeOfType<NotFoundResult>();
                (await owner.Create(id)).ShouldBeOfType<NotFoundResult>();
                (await owner.Create(Mapping(0, id, "new"))).ShouldBeOfType<NotFoundResult>();
                (await owner.Edit(id, Mapping(id, 1, "new"))).ShouldBeOfType<NotFoundResult>();
            }
            (await owner.Edit(1, Mapping(1, 2, "member"))).ShouldBeOfType<ForbidResult>();

            var duplicate = Controller();
            (await duplicate.Create(Mapping(0, 1, "member"))).ShouldBeOfType<ViewResult>();
            duplicate.ModelState.ContainsKey(nameof(SquareEmployeeMapping.SquareTeamMemberId)).ShouldBeTrue();
            var whitespace = Controller();
            (await whitespace.Create(Mapping(0, 1, " member"))).ShouldBeOfType<ViewResult>();
            whitespace.ModelState.ContainsKey(nameof(SquareEmployeeMapping.SquareTeamMemberId)).ShouldBeTrue();

            var edit = Mapping(1, 1, "member");
            edit.WhenCreatedUTC = DateTime.MinValue;
            (await owner.Edit(1, edit)).ShouldBeOfType<RedirectToActionResult>();
            var rows = await db.SquareEmployeeMappings.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
            rows.Count.ShouldBe(4);
            rows[0].WhenCreatedUTC.ShouldBe(created);
            rows[0].FourthEmployeeNumber.ShouldBe("00029");
            rows.Skip(1).ShouldAllBe(x => x.FourthEmployeeNumber == "00017");

            (await owner.Create(Mapping(0, 1, "new"))).ShouldBeOfType<RedirectToActionResult>();
            var added = await db.SquareEmployeeMappings.AsNoTracking().SingleAsync(x => x.SquareTeamMemberId == "new");
            added.StoreIntegrationId.ShouldBe(1);
            added.FourthEmployeeNumber.ShouldBe("00029");
            (await owner.DeleteConfirmed(added.Id)).ShouldBeOfType<RedirectToActionResult>();
            (await db.SquareEmployeeMappings.AnyAsync(x => x.Id == added.Id)).ShouldBeFalse();

            static SquareEmployeeMapping Mapping(int id, int store, string member) => new()
            {
                Id = id, StoreIntegrationId = store, SquareTeamMemberId = member, FourthEmployeeNumber = "00029", Active = true
            };
        }
    }
}
