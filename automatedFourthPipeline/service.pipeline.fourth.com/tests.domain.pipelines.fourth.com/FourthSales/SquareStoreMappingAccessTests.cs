using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;
using Shouldly;
using web.pipeline.fourth.com.Controllers.Configs;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareStoreMappingAccessTests
    {
        [Test]
        public async Task OnlyOwnerCanChangeTheirMappingAndOneVerifiedLocationCannotBeMappedTwice()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.AddRange(new Brand { Id = 1, Active = true }, new Brand { Id = 2, Active = true });
            db.ClientAccesses.Add(new ClientAccess { BrandId = 1, UserId = "owner", Email = "owner@example.invalid", IsOwner = true });
            for (var id = 1; id <= 3; id++)
            {
                db.Stores.Add(new Store { Id = id, BrandId = id == 2 ? 2 : 1, Active = true });
                db.StoreIntegrations.Add(new StoreIntegration { Id = id, StoreId = id, Active = true,
                    IntegrationType = IntegrationTypes.SquareToFourthPosSales });
            }
            db.SquareStoreConfigs.Add(new SquareStoreConfig { Id = 2, StoreIntegrationId = 2, LocationId = "foreign", Active = true });
            db.CredentialsPool.Add(new BaseCredential { Id = 5, BrandId = 1, Active = true, CredentialType = CredentialTypes.SquareApi });
            await db.SaveChangesAsync();
            var fixture = new LocationVerifier();
            SquareStoreConfigsController Controller() => new(db, new ClientAccessService(db), fixture)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "test"))
                } }
            };
            var owner = Controller();
            (await owner.Details(2)).ShouldBeOfType<NotFoundResult>();
            (await owner.DeleteConfirmed(2)).ShouldBeOfType<NotFoundResult>();
            (await owner.Create(Mapping(2, "foreign"))).ShouldBeOfType<NotFoundResult>();
            fixture.Requested.ShouldBeEmpty();
            (await Controller().Create(Mapping(1, "unconfirmed"))).ShouldBeOfType<ViewResult>();
            (await owner.Create(Mapping(1, "valid"))).ShouldBeOfType<RedirectToActionResult>();
            (await Controller().Create(Mapping(3, "valid"))).ShouldBeOfType<ViewResult>();
            fixture.Requested.ShouldBe(new[] { "unconfirmed", "valid", "valid" });
            var result = (ViewResult)await owner.Index();
            var mapped = ((IEnumerable<SquareStoreConfig>)result.Model).Single();
            mapped.LocationId.ShouldBe("valid");
            var transfer = Mapping(2, "valid");
            transfer.Id = mapped.Id;
            (await owner.Edit(mapped.Id, transfer)).ShouldBeOfType<ForbidResult>();
            (await db.SquareStoreConfigs.CountAsync()).ShouldBe(2);

            static SquareStoreConfig Mapping(int id, string location) => new()
            {
                StoreIntegrationId = id, LocationId = location, Active = true
            };
        }

        private sealed class LocationVerifier : ISquareStoreLocationVerifier
        {
            public List<string> Requested { get; } = [];
            public Task<int> VerifyAsync(int brandId, string locationId, CancellationToken ct)
            {
                brandId.ShouldBe(1);
                Requested.Add(locationId);
                if (locationId != "valid") throw new SquareWorkerProbeRejectedException("Unconfirmed location.");
                return Task.FromResult(5);
            }
        }
    }
}
