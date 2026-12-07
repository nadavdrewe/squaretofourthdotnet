using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using web.pipeline.fourth.com.Controllers.Configs;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class FourthMappingAdminTests
    {
        private FourthPipelineContext context;
        private FourthSalesApiStoreConfigsController controller;

        [SetUp]
        public async Task Setup()
        {
            context = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var brandA = new Brand { Name = "Customer A" };
            var brandB = new Brand { Name = "Customer B" };
            var integrationA = new StoreIntegration { Store = new Store { Name = "Shop A", Brand = brandA } };
            var integrationB = new StoreIntegration { Store = new Store { Name = "Shop B", Brand = brandB } };
            context.StoreIntegrations.AddRange(integrationA, integrationB);
            context.ClientAccesses.Add(new ClientAccess { Brand = brandA, UserId = "user-a", Email = "a@example.invalid", Active = true });
            var mappingA = FourthStoreMappingTests.ValidSalesConfig();
            mappingA.StoreIntegration = integrationA;
            var mappingB = FourthStoreMappingTests.ValidSalesConfig();
            mappingB.StoreIntegration = integrationB;
            context.FourthSalesApiStoreConfig.AddRange(mappingA, mappingB);
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            controller = new FourthSalesApiStoreConfigsController(context, new ClientAccessService(context))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-a") }, "test"))
                    }
                }
            };
            controller.TempData = new TempDataDictionary(controller.HttpContext, new MemoryTempDataProvider());
        }

        [TearDown]
        public void Dispose() => context.Dispose();

        [Test]
        public async Task IndexAndReadsAreScopedToCustomer()
        {
            var result = (ViewResult)await controller.Index();
            var mappings = (System.Collections.Generic.IEnumerable<FourthSalesApiStoreConfig>)result.Model;
            mappings.Select(x => x.StoreIntegration.Store.Name).ShouldBe(new[] { "Shop A" });
            (await controller.Details(2)).ShouldBeOfType<NotFoundResult>();
            (await controller.Edit((int?)2)).ShouldBeOfType<NotFoundResult>();
            (await controller.Delete(2)).ShouldBeOfType<NotFoundResult>();
            (await controller.Workforce(2)).ShouldBeOfType<NotFoundResult>();
        }

        [Test]
        public async Task CrossCustomerWritesAreRejected()
        {
            var forged = FourthStoreMappingTests.ValidSalesConfig();
            forged.StoreIntegrationId = 2;
            (await controller.Create(forged)).ShouldBeOfType<ForbidResult>();
            forged.Id = 2;
            (await controller.Edit(2, forged)).ShouldBeOfType<NotFoundResult>();
            (await controller.DeleteConfirmed(2)).ShouldBeOfType<NotFoundResult>();
            (await controller.Workforce(new FourthWorkforceStoreConfig { StoreIntegrationId = 2, Active = true, LocationCode = "forged" })).ShouldBeOfType<ForbidResult>();
            (await context.FourthSalesApiStoreConfig.FindAsync(2)).SiteLocationCode.ShouldBe("00012");
            (await context.FourthWorkforceStoreConfigs.CountAsync()).ShouldBe(0);
        }

        [Test]
        public async Task EditCannotReassignAnExistingMappingToAnotherStore()
        {
            var forged = FourthStoreMappingTests.ValidSalesConfig();
            forged.Id = 1;
            forged.StoreIntegrationId = 2;
            (await controller.Edit(1, forged)).ShouldBeOfType<ForbidResult>();
        }

        [Test]
        public async Task ConfirmingIncompleteSalesCodesReturnsValidationErrors()
        {
            var invalid = FourthStoreMappingTests.ValidSalesConfig();
            invalid.Id = 1;
            invalid.StoreIntegrationId = 1;
            invalid.SiteLocationCode = " ";
            (await controller.Edit(1, invalid)).ShouldBeOfType<ViewResult>();
            controller.ModelState.IsValid.ShouldBeFalse();
            (await context.FourthSalesApiStoreConfig.FindAsync(1)).SiteLocationCode.ShouldBe("00012");
        }

        [Test]
        public async Task WorkforceRequiresCodeWhenActivating()
        {
            (await controller.Workforce(new FourthWorkforceStoreConfig { StoreIntegrationId = 1, Active = true })).ShouldBeOfType<ViewResult>();
            controller.ModelState.IsValid.ShouldBeFalse();
            (await context.FourthWorkforceStoreConfigs.CountAsync()).ShouldBe(0);
        }

        [Test]
        public async Task WorkforceMappingUpdatesWithoutDuplicatingOrChangingSalesCodes()
        {
            (await controller.Workforce(new FourthWorkforceStoreConfig { StoreIntegrationId = 1, Active = true, LocationCode = "000WF" }))
                .ShouldBeOfType<RedirectToActionResult>();
            var saved = await context.FourthWorkforceStoreConfigs.SingleAsync();
            var originalCreated = saved.WhenCreatedUTC;
            (await controller.Workforce(new FourthWorkforceStoreConfig { StoreIntegrationId = 1, Active = true, LocationCode = "000WF2" }))
                .ShouldBeOfType<RedirectToActionResult>();
            (await context.FourthWorkforceStoreConfigs.CountAsync()).ShouldBe(1);
            saved.LocationCode.ShouldBe("000WF2");
            saved.WhenCreatedUTC.ShouldBe(originalCreated);
            (await context.FourthSalesApiStoreConfig.FindAsync(1)).SiteLocationCode.ShouldBe("00012");
        }

        [Test]
        public async Task SavingSalesWithBlankUnitIdPreservesCreationTimestamp()
        {
            var existing = await context.FourthSalesApiStoreConfig.AsNoTracking().SingleAsync(x => x.Id == 1);
            var edited = FourthStoreMappingTests.ValidSalesConfig();
            edited.Id = 1;
            edited.StoreIntegrationId = 1;
            edited.RevenueCenterDescription = "Updated counter";
            (await controller.Edit(1, edited)).ShouldBeOfType<RedirectToActionResult>();
            context.ChangeTracker.Clear();
            var saved = await context.FourthSalesApiStoreConfig.FindAsync(1);
            saved.UnitId.ShouldBeNull();
            saved.RevenueCenterDescription.ShouldBe("Updated counter");
            saved.WhenCreatedUTC.ShouldBe(existing.WhenCreatedUTC);
            saved.WhenUpdatedUTC.ShouldBeGreaterThan(existing.WhenUpdatedUTC);
        }

        [Test]
        public async Task PlatformAdminCanReadAllCustomers()
        {
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Administrator") }, "test"));
            var result = (ViewResult)await controller.Index();
            ((System.Collections.Generic.IEnumerable<FourthSalesApiStoreConfig>)result.Model).Count().ShouldBe(2);
        }

        private sealed class MemoryTempDataProvider : ITempDataProvider
        {
            public System.Collections.Generic.IDictionary<string, object> LoadTempData(HttpContext httpContext) => new System.Collections.Generic.Dictionary<string, object>();
            public void SaveTempData(HttpContext httpContext, System.Collections.Generic.IDictionary<string, object> values) { }
        }
    }
}
