using System;
using System.IO;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Enum;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fourth.com;
using Shouldly;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class PosGatewayConnectionTests
    {
        [Test]
        public async Task GatewayConfigurationIsIsolatedByBrandStoreAndEnvironmentAndPortalNeverReturnsPassword()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            for (var i = 1; i <= 2; i++)
            {
                db.Brands.Add(new Brand { Id = i, Name = $"Brand {i}", Active = true });
                db.Stores.Add(new Store { Id = i, BrandId = i, Name = $"Store {i}", Active = true });
                db.StoreIntegrations.Add(new StoreIntegration { Id = i, StoreId = i, Active = true,
                    IntegrationType = IntegrationTypes.SquareToFourthPosSales });
                db.SquareStoreConfigs.Add(new SquareStoreConfig { Id = i, StoreIntegrationId = i, Active = true, LocationId = $"loc-{i}" });
                db.FourthSalesApiStoreConfig.Add(new FourthSalesApiStoreConfig { Id = i, StoreIntegrationId = i,
                    Active = true, SiteLocationCode = "001", RevenueCenter = "02", RevenueCenterDescription = "Sales",
                    MappingsConfirmed = true, RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore });
            }
            db.ClientAccesses.Add(new ClientAccess { BrandId = 1, UserId = "owner", Email = "owner@example.invalid", IsOwner = true });
            var key = new SquareOAuthSecretStorage("test", _ => Convert.ToBase64String(new byte[32]));
            var row = new PosGatewayConnection { StoreIntegrationId = 1, Environment = PosGatewayConnections.Production };
            var test = new PosGatewayConnection { StoreIntegrationId = 2, Environment = PosGatewayConnections.Test };
            foreach (var target in new[] { row, test })
                PosGatewayConnections.Stage(target, target.StoreIntegrationId, "001", "https://fourth.example/epos/Token",
                    "https://fourth.example/epos/api/files", "operator", "not-stored-in-clear", key);
            row.Enabled.ShouldBeFalse();
            row.EncryptedPassword.ShouldNotContain("not-stored-in-clear");
            key.OpenPosGatewayPassword(1, row).ShouldBe("not-stored-in-clear");
            Should.Throw<InvalidOperationException>(() => key.OpenPosGatewayPassword(2, row));
            row.FilesUrl = "https://fourth.example/other/api/files";
            Should.Throw<InvalidOperationException>(() => key.OpenPosGatewayPassword(1, row));
            row.FilesUrl = "https://fourth.example/epos/api/files";
            db.PosGatewayConnections.AddRange(row, test);
            await db.SaveChangesAsync();
            var scopedRequest = new PosGatewayTestRequest(2, 2, null);
            (await PosGatewayTestPreflight.CheckAsync(db, scopedRequest, key)).PayloadSha256.ShouldBeNull();
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                PosGatewayTestPreflight.CheckAsync(db, scopedRequest with { BrandId = 1 }, key));
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                PosGatewayTestPreflight.CheckAsync(db, new PosGatewayTestRequest(1, 1, null), key));
            const string Header = "SiteLocationCode,TradingDate,RevenueCentreCode,TransactionTypeCode,MajorGroupDesc,FamilyGroupDesc,UnitId,TenderTypeCode,TenderAmount,TransactionId,CheckCode,Time,RecordActivityCode,TransactionStartEnd,Currency,PricePaid,SalesItemPLU\r\n";
            const string Sales = "001,2026-04-18,02,TAB_OPEN,,,,,0,t1,c1,09:00:01,1,1,,0,\r\n" +
                "001,2026-04-18,02,SALES_ITEM,Food,Bagels,,,0,t2,c1,09:00:02,2,0,GBP,5,BAGEL1\r\n" +
                "001,2026-04-18,02,MODIFIER_ITEM,Food,Bagels,,,0,t3,c1,09:00:03,3,0,GBP,1,EXTRA1\r\n" +
                "001,2026-04-18,02,SERVICE_CHARGE,Hospitality,Hospitality,,,0.60,t4,c1,09:00:04,4,0,GBP,0,FEE\r\n" +
                "001,2026-04-18,02,TENDER,,,,CARD,4,t5,c1,09:00:05,5,0,GBP,0,\r\n" +
                "001,2026-04-18,02,TENDER,,,,CASH,2.60,t6,c1,09:00:06,6,0,GBP,0,\r\n" +
                "001,2026-04-18,02,TAB_CLOSE,,,,,6,t7,c1,09:00:07,7,2,GBP,6,\r\n";
            var artifact = Path.Combine(Path.GetTempPath(), $"pos-preflight-{Guid.NewGuid():N}.csv");
            try
            {
                var fileRequest = scopedRequest with { CsvPath = artifact };
                await File.WriteAllTextAsync(artifact, Header + Sales);
                var result = await PosGatewayTestPreflight.CheckAsync(db, fileRequest, key);
                result.TradingDate.ShouldBe(new DateOnly(2026, 4, 18));
                result.PayloadSha256.ShouldBe(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(artifact))));
                var pinned = fileRequest with { ExpectedSha256 = result.PayloadSha256.ToLowerInvariant() };
                (await PosGatewayTestPreflight.CheckAsync(db, pinned, key)).PayloadSha256.ShouldBe(result.PayloadSha256);
                var reviewedMapping = await PosGatewayConnections.ReadMappingAsync(db, 2, 2);
                var reviewed = pinned with { ReviewedMappingSha256 = reviewedMapping.Sha256.ToLowerInvariant(),
                    ReviewedDate = new DateOnly(2026, 4, 18) };
                (await PosGatewayTestPreflight.CheckAsync(db, reviewed, key)).ReviewedScopeMatched.ShouldBeTrue();
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => PosGatewayTestPreflight.CheckAsync(db,
                    reviewed with { ReviewedDate = new DateOnly(2026, 4, 19) }, key))).Message.ShouldContain("reviewed trading date");
                var squareMapping = await db.SquareStoreConfigs.SingleAsync(x => x.StoreIntegrationId == 2);
                squareMapping.LocationId = "replacement-location"; // CSV site/centre and bytes have not changed.
                await db.SaveChangesAsync();
                (await PosGatewayTestPreflight.CheckAsync(db, pinned, key)).ReviewedScopeMatched.ShouldBeFalse();
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                    PosGatewayTestPreflight.CheckAsync(db, reviewed, key))).Message.ShouldContain("reviewed preview mapping");
                squareMapping.LocationId = "loc-2";
                await db.SaveChangesAsync();
                await File.WriteAllTextAsync(artifact, Header + Sales.Replace("Food,Bagels", "Food,Rolls"));
                await PosGatewayTestPreflight.CheckAsync(db, fileRequest, key); // still structurally valid
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                    PosGatewayTestPreflight.CheckAsync(db, pinned, key))).Message.ShouldContain("reviewed preview SHA-256");
                foreach (var broken in new[] { Sales.Replace("CASH,2.60", "CASH,2.59"),
                    Sales.Replace("7,2,GBP,6", "7,2,GBP,7"), Sales.Replace("2,0,GBP,5", "2,0,GBP,4") })
                {
                    await File.WriteAllTextAsync(artifact, Header + broken);
                    (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                        PosGatewayTestPreflight.CheckAsync(db, fileRequest, key))).Message.ShouldContain("does not balance");
                }
                await File.WriteAllTextAsync(artifact, Header + Sales + "001,2026-04-18,02,TENDER,,,,CARD_REFUND,-1,t8,c1,09:00:08,1,0,GBP,0,\r\n");
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                    PosGatewayTestPreflight.CheckAsync(db, fileRequest, key))).Message.ShouldContain("refund");
                foreach (var voidType in new[] { "VOID_ITEM", "VOID_ERROR" })
                {
                    // A held refund fixture doesn't have to contain a negative tender to be rejected.
                    var withVoid = Sales.Replace("001,2026-04-18,02,TAB_CLOSE",
                        $"001,2026-04-18,02,{voidType},Food,Bagels,,,0,v1,c1,09:00:06,7,0,GBP,-1,\r\n001,2026-04-18,02,TAB_CLOSE")
                        .Replace("09:00:07,7,2", "09:00:07,8,2");
                    await File.WriteAllTextAsync(artifact, Header + withVoid);
                    (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                        PosGatewayTestPreflight.CheckAsync(db, fileRequest, key))).Message.ShouldContain("refund");
                }
                await File.WriteAllTextAsync(artifact, Header + Sales.Replace(",02,", ",03,"));
                await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                    PosGatewayTestPreflight.CheckAsync(db, fileRequest, key));
                await File.WriteAllTextAsync(artifact, Header + Sales.Replace("GBP", "USD"));
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                    PosGatewayTestPreflight.CheckAsync(db, fileRequest, key))).Message.ShouldContain("UK-only");
                db.ChangeTracker.HasChanges().ShouldBeFalse();
            }
            finally { File.Delete(artifact); }
            var mapping = await PosGatewayConnections.ReadMappingAsync(db, 1, 1);
            var otherMapping = await PosGatewayConnections.ReadMappingAsync(db, 2, 2);
            (await PosGatewayConnections.FindScheduledAsync(db, 1, 1, "Production", mapping.Destination)).ShouldBeNull();
            row.Enabled = test.Enabled = true;
            row.ApprovalReference = test.ApprovalReference = "acceptance";
            row.ApprovedAtUtc = test.ApprovedAtUtc = DateTime.UtcNow;
            row.ApprovedMappingSha256 = mapping.Sha256;
            test.ApprovedMappingSha256 = otherMapping.Sha256;
            await db.SaveChangesAsync();
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => PosGatewayTestPreflight.CheckAsync(db, scopedRequest, key));
            var selected = await PosGatewayConnections.FindScheduledAsync(db, 1, 1, "Production", mapping.Destination);
            selected.Id.ShouldBe(row.Id);
            (await PosGatewayConnections.IsSameScheduledConnectionAsync(db, 1, 1, mapping.Destination, selected)).ShouldBeTrue();
            row.Enabled = false;
            await db.SaveChangesAsync();
            (await PosGatewayConnections.IsSameScheduledConnectionAsync(db, 1, 1, mapping.Destination, selected)).ShouldBeFalse();
            row.Enabled = true;
            row.ApprovedAtUtc = selected.ApprovedAtUtc.Value.AddSeconds(1);
            await db.SaveChangesAsync();
            (await PosGatewayConnections.IsSameScheduledConnectionAsync(db, 1, 1, mapping.Destination, selected)).ShouldBeFalse();
            selected = await PosGatewayConnections.FindScheduledAsync(db, 1, 1, "Production", mapping.Destination);
            (await PosGatewayConnections.FindScheduledAsync(db, 2, 1, "Production", mapping.Destination)).ShouldBeNull();
            (await PosGatewayConnections.FindScheduledAsync(db, 1, 2, "Production", otherMapping.Destination)).ShouldBeNull();
            (await PosGatewayConnections.FindScheduledAsync(db, 2, 2, "Production", otherMapping.Destination)).ShouldBeNull();
            (await PosGatewayConnections.FindScheduledAsync(db, 1, 1, "Sandbox", mapping.Destination)).ShouldBeNull();

            var controller = new PosGatewayConnectionsController(db, new ClientAccessService(db))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "test"))
                } }
            };
            var page = (PosConnectionPage)((ViewResult)await controller.Index(1)).Model;
            page.Connections[0].TokenUrl.ShouldBeNull();
            page.Connections[0].Username.ShouldBeNull();
            page.Connections[0].ApprovalCurrent.ShouldBeTrue();
            (await controller.Index(2)).ShouldBeOfType<NotFoundResult>();
            (await controller.Stage(1, "Production", null, null, null, null)).ShouldBeOfType<ForbidResult>();
            (await controller.SetProductionState(1, false, null)).ShouldBeOfType<ForbidResult>();
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Administrator")], "test"));
            (await controller.SetProductionState(1, true, "review", row.StagedAtUtc.AddSeconds(-1).Ticks, mapping.Sha256))
                .ShouldBeOfType<ConflictObjectResult>();

            var changedRow = await db.FourthSalesApiStoreConfig.SingleAsync(x => x.Id == 1);
            changedRow.RevenueCenter = "03"; // Same site, different destination.
            await db.SaveChangesAsync();
            var replacement = await PosGatewayConnections.ReadMappingAsync(db, 1, 1);
            replacement.Sha256.ShouldNotBe(mapping.Sha256);
            (await PosGatewayConnections.IsSameScheduledConnectionAsync(db, 1, 1, mapping.Destination, selected)).ShouldBeFalse();
            (await PosGatewayConnections.FindScheduledAsync(db, 1, 1, "Production", mapping.Destination)).ShouldBeNull();
            (await PosGatewayConnections.FindScheduledAsync(db, 1, 1, "Production", replacement.Destination)).ShouldBeNull();
            (await controller.SetProductionState(1, true, "review", row.StagedAtUtc.Ticks, mapping.Sha256))
                .ShouldBeOfType<ConflictObjectResult>();
            ((PosConnectionPage)((ViewResult)await controller.Index(1)).Model).Connections[0].ApprovalCurrent.ShouldBeFalse();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ResetClearsApprovalCommittedAfterTheDisabledRowWasLoaded(bool restage)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1 });
            db.Stores.Add(new Store { Id = 1, BrandId = 1 });
            db.StoreIntegrations.Add(new StoreIntegration { Id = 1, StoreId = 1, IntegrationType = IntegrationTypes.SquareToFourthPosSales });
            var key = new SquareOAuthSecretStorage("test", _ => Convert.ToBase64String(new byte[32]));
            var stale = new PosGatewayConnection { StoreIntegrationId = 1, Environment = PosGatewayConnections.Production };
            Stage(stale, "first-user");
            db.PosGatewayConnections.Add(stale);
            await db.SaveChangesAsync();
            await using var concurrent = new FourthPipelineContext(options);
            var approved = await concurrent.PosGatewayConnections.SingleAsync();
            approved.Enabled = true;
            approved.ApprovalReference = "pilot-reference";
            approved.ApprovedAtUtc = DateTime.UtcNow;
            approved.ApprovedMappingSha256 = new string('A', 64);
            await concurrent.SaveChangesAsync();

            // This request only saw a disabled connection, so those four fields would
            // otherwise look unchanged to EF, despite the newer approval in the database.
            stale.Enabled.ShouldBeFalse();
            if (restage) Stage(stale, "replacement-user");
            PosGatewayConnections.PersistApprovalReset(db, stale);
            await db.SaveChangesAsync();
            if (restage)
            {
                approved.ApprovalReference = "stale-approval-attempt";
                await Should.ThrowAsync<DbUpdateConcurrencyException>(() => concurrent.SaveChangesAsync());
            }
            await concurrent.Entry(approved).ReloadAsync();
            approved.Enabled.ShouldBeFalse();
            approved.ApprovalReference.ShouldBeNull();
            approved.ApprovedAtUtc.ShouldBeNull();
            approved.ApprovedMappingSha256.ShouldBeNull();
            approved.Username.ShouldBe(restage ? "replacement-user" : "first-user");

            void Stage(PosGatewayConnection row, string username) => PosGatewayConnections.Stage(row, 1, "001",
                "https://fourth.example/epos/Token", "https://fourth.example/epos/api/files", username, "fixture-password", key);
        }

        [Test]
        public void PreflightCommandRequiresBrandAndIntegrationAndDoesNotRecogniseUploadFlags()
        {
            var command = PosGatewayTestRequest.Command;
            PosGatewayTestRequest.TryParse([command, "1", "2"], out var scoped).ShouldBeTrue();
            scoped.ShouldBe(new PosGatewayTestRequest(1, 2, null));
            PosGatewayTestRequest.TryParse([command, "1", "2", "preview.csv", "--send"], out _).ShouldBeFalse();
            var hash = new string('a', 64);
            PosGatewayTestRequest.TryParse([command, "1", "2", "preview.csv", "--expected-sha256", hash], out var pinned)
                .ShouldBeTrue();
            pinned.ExpectedSha256.ShouldBe(hash);
            PosGatewayTestRequest.TryParse([command, "1", "2", "preview.csv", "--expected-sha256", hash,
                "--reviewed-scope", hash, "2026-04-18"], out var reviewed).ShouldBeTrue();
            reviewed.ReviewedDate.ShouldBe(new DateOnly(2026, 4, 18));
            reviewed.ReviewedMappingSha256.ShouldBe(hash);
            PosGatewayTestRequest.TryParse([command, "1", "2", "preview.csv", "--expected-sha256", hash,
                "--reviewed-scope", hash, "2026-02-30"], out _).ShouldBeFalse();
            PosGatewayTestRequest.TryParse([command, "1", "2", "preview.csv", "--expected-sha256", new string('z', 64)], out _)
                .ShouldBeFalse();
            PosGatewayTestRequest.TryParse([command, "BBagel"], out _).ShouldBeFalse();
        }
    }
}
