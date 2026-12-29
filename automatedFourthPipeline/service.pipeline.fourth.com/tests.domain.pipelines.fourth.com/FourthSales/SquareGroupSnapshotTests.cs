using System;
using System.IO;
using Microsoft.EntityFrameworkCore;
using domain.pipeline.fourth.com.Models;
using System.Linq;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;
using squareservice.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class SquareGroupSnapshotTests
{
    [TestCase(false, 5, 0)]
    [TestCase(true, 5, 1)]
    [TestCase(true, 6, 0)]
    public async System.Threading.Tasks.Task BlankSkuMailIsScopedAndEscaped(bool enabled, int brand, int copies)
    {
        using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        db.BlankSkuRecipients.Add(new() { Brand = new() { Id = 5, Active = true, Name = "Test" },
            Email = "store@example.org", Enabled = enabled });
        db.SaveChanges();
        using var mail = new System.Net.Mail.MailMessage("alerts@example.org", "owner@example.org");
        var alert = new PipelineFailureAlert { BrandId = brand, BrandName = "Test", StoreName = "Camden",
            DataType = "Catalogue", Catalogue = new SquareGroupSnapshot(Guid.NewGuid(), ["Drinks"], 0, 1)
            { MissingSkuExamples = ["Apple Juice <Large>"] } };
        await BlankSkuEmail.ApplyAsync(mail, alert, db);
        mail.To.Single().Address.ShouldBe("owner@example.org");
        mail.CC.Count.ShouldBe(0);
        mail.Bcc.Count.ShouldBe(copies);
        using var reader = new StreamReader(mail.AlternateViews.Single().ContentStream);
        var html = reader.ReadToEnd();
        html.ShouldContain("Apple Juice &lt;Large&gt;");
        html.ShouldContain("Drinks");
        html.ShouldNotContain("store@example.org");
        using var clean = new System.Net.Mail.MailMessage();
        alert.Catalogue = alert.Catalogue with { MissingSkus = 0 };
        await BlankSkuEmail.ApplyAsync(clean, alert, db);
        clean.Bcc.Count.ShouldBe(0);
        clean.AlternateViews.Count.ShouldBe(0);
    }

    [Test]
    public void OnlyCountsSellableVariationsAtTheVerifiedStoreAndRespectsReportingCategory()
    {
        static CatalogObject Variant(string sku, bool sellable = true, string exclude = null) =>
            new(new CatalogObject.ItemVariation(new CatalogObjectItemVariation
            {
                Id = Guid.NewGuid().ToString("N"), AbsentAtLocationIds = exclude == null ? [] : [exclude],
                ItemVariationData = new CatalogItemVariation { Sku = sku, Sellable = sellable }
            }));
        var category = new CatalogObjectCategory { Id = "a", CategoryData = new CatalogCategory { Name = "Food Extra" } };
        var other = new CatalogObjectCategory { Id = "b", CategoryData = new CatalogCategory { Name = "Pre-Order Platters" } };
        var catalog = new SquareBrandSalesDataset
        {
            allCategories = [category, other],
            allItems = [
                new CatalogObjectItem { Id = "one", ItemData = new CatalogItem { Name = "Apple Juice", ReportingCategory = category, CategoryId = "b",
                    Variations = [Variant(null), Variant(null, false), Variant(null, exclude: "camden"), Variant("1")] } },
                new CatalogObjectItem { Id = "two", PresentAtAllLocations = false, PresentAtLocationIds = ["other"],
                    ItemData = new CatalogItem { Categories = [other], Variations = [Variant("2")] } },
                new CatalogObjectItem { Id = "three", ItemData = new CatalogItem { Categories = [category,other], Variations = [Variant("3")] } },
                new CatalogObjectItem { Id = "four", ItemData = new CatalogItem { IsArchived = true, CategoryId = "b", Variations = [Variant(null)] } }
            ]
        };
        var snapshot = SquareGroupSnapshot.Capture(5, 3, "seller", "camden", catalog);
        snapshot.Groups.ShouldBe(new[] { "Food Extra" });
        snapshot.MissingGroups.ShouldBe(1);
        snapshot.MissingSkus.ShouldBe(1);
        snapshot.AlertTitle.ShouldContain("Blank Square SKUs: 1");
        snapshot.Describe(null).Split("Initial Square major groups")[0].ShouldContain("Apple Juice");
        snapshot.MissingSkuExamples.ShouldBe(new[] { "Apple Juice" });
        snapshot.Describe(null).ShouldContain("Apple Juice");
        var original = catalog.allItems.First().ItemData.Variations.First().AsItemVariation();
        var replacement = catalog.allItems.First().ItemData.Variations.Last().AsItemVariation();
        original.ItemVariationData.Sku = "first";
        replacement.ItemVariationData.Sku = " ";
        var changed = SquareGroupSnapshot.Capture(5, 3, "seller", "camden", catalog);
        changed.MissingSkus.ShouldBe(1);
        changed.Matches(snapshot).ShouldBeFalse();
        changed.Matches(SquareGroupSnapshot.Capture(5, 3, "seller", "camden", catalog)).ShouldBeTrue();
        SquareGroupSnapshot.Capture(5, 4, "seller", "other", catalog).Groups
            .ShouldBe(new[] { "Food Extra", "Pre-Order Platters" });
        SquareGroupSnapshot.Capture(5, 3, "other-seller", "camden", catalog).ScopeId.ShouldNotBe(snapshot.ScopeId);
        SquareGroupSnapshot.Capture(5, 3, "seller", "camden", new()).ShouldBeNull();
    }

    [Test]
    public void MissingCodesGiveOneBoundedSingleLineNoticePerProduct()
    {
        SalesAlertPolicy.MissingProducts([]).ShouldBeEmpty();
        var text = SalesAlertPolicy.MissingProducts(["Tea", "Tea", "Coffee\nLarge", new string('a', 400)]);
        text.ShouldContain("Tea; Coffee Large;");
        text.ShouldNotContain("Tea; Tea");
        text.ShouldNotContain("\n");
        text.Length.ShouldBeLessThan(300);
    }

    [Test]
    public void ChangeNoticeSurvivesRestartUsesLastSuccessfulMailAndNeverSuppressesReintroducedGroups()
    {
        var scratch = Directory.CreateTempSubdirectory("square-groups-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var path = Path.Combine(scratch.FullName, "alerts");
            var initial = new SquareGroupSnapshot(Guid.NewGuid(), ["Original"], 0, 0);
            var next = initial with { Groups = ["Food Extra", "Pre-Order Platters"], MissingSkus = 10 };
            var outbox = new PipelineAlertOutbox(path);
            void Observe(SquareGroupSnapshot s) =>
                outbox.Save(PendingPipelineAlert.New(new PipelineFailureAlert { Catalogue = s }, now));
            PendingPipelineAlert[] Due() => outbox.ReadDue(now, () => Assert.Fail()).ToArray();
            Observe(initial);
            var first = Due().Single();
            first.Alert.Summary.ShouldContain("Initial Square major groups");
            outbox.Complete(first,true);
            outbox = new PipelineAlertOutbox(path);
            Observe(initial);
            Due().ShouldBeEmpty();
            Observe(next);
            var changed = Due().Single();
            changed.Alert.Summary.ShouldContain("Added in Square (2)");
            changed.Alert.Summary.ShouldContain("Food Extra");
            changed.Alert.Summary.ShouldContain("No longer in the active Square catalogue (1)");
            changed.Alert.Summary.ShouldContain("Without a SKU: 10");
            outbox.Save(changed.AfterFailure(now));
            outbox = new PipelineAlertOutbox(path);
            Observe(next);
            Due().ShouldBeEmpty();
            now = now.AddMinutes(3);
            outbox.Complete(Due().Single(), false);
            Observe(next);
            outbox.Complete(Due().Single(), true);
            Observe(initial);
            Due().Single().Alert.Summary.ShouldContain("Added in Square (1)");
            Observe(next); // reverted before the pending notice was mailed
            Due().ShouldBeEmpty();
            Observe(next with { ScopeId = Guid.NewGuid() });
            Due().Single().Alert.Summary.ShouldContain("Initial Square major groups");
        }
        finally { scratch.Delete(true); }
    }
}
