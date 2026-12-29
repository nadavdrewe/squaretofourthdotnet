using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using web.pipeline.fourth.com.Controllers;

public class BlankSkuPortalTests
{
    private sealed class Memory : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    [Test]
    public async Task RecipientLifecycle()
    {
        var type = typeof(BlankSkuRecipientsController);
        type.GetCustomAttribute<AuthorizeAttribute>().Roles.ShouldBe("Administrator");
        foreach (var action in new[] { "Save", "SetEnabled" })
        {
            type.GetMethod(action).GetCustomAttribute<HttpPostAttribute>().ShouldNotBeNull();
            type.GetMethod(action).GetCustomAttribute<ValidateAntiForgeryTokenAttribute>().ShouldNotBeNull();
        }
        using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        db.Brands.Add(new() { Id=1, Name="One", Active=true });
        db.Brands.Add(new() { Id=2, Name="Two", Active=true });
        db.SaveChanges();
        var c = new BlankSkuRecipientsController(db) { TempData = new TempDataDictionary(new DefaultHttpContext(), new Memory()) };
        const string email = "one@example.org";
        await c.Save(1,null,email,null);
        await c.Save(1,null,email.ToUpperInvariant(),null);
        await c.Save(1,null,"bad",null);
        var row = db.BlankSkuRecipients.AsNoTracking().Single();
        row.Enabled.ShouldBeFalse();
        bool Enabled() => db.BlankSkuRecipients.AsNoTracking().Single().Enabled;
        await c.SetEnabled(2,row.Id,email,true);
        await c.Save(2,row.Id,"wrong@example.org",email);
        Enabled().ShouldBeFalse();
        await c.SetEnabled(1,row.Id,email,true);
        Enabled().ShouldBeTrue();
        await c.SetEnabled(1,row.Id,email,false);
        Enabled().ShouldBeFalse();
        await c.SetEnabled(1,row.Id,email,true);
        await c.Save(1,row.Id,"new@example.org",email);
        await c.SetEnabled(1,row.Id,email,true);
        Enabled().ShouldBeFalse();
        db.BlankSkuRecipients.AsNoTracking().Single().Email.ShouldBe("new@example.org");
        var page = (ViewResult)await c.Index(2);
        ((BlankSkuRecipientsController.Page)page.Model).Recipients.ShouldBeEmpty();
    }
}
