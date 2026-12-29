using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Square;
using web.pipeline.fourth.com;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

namespace tests.nightlydashboard;

[TestFixture]
public class NightlyDashboardTests
{
    [Test]
    public void HighlightsDistinguishDiscountedOrdersFromZeroNetAndMissingEvidence()
    {
        var store = new SalesChoice(10,"Store");
        var day = new DateOnly(2026,12,14);
        var discounted = new SalesNight(store,day,[],[]);
        discounted.Figures.Add(new SalesBreakdown { Orders=1, Discounts=20.65m });
        var offset = new SalesNight(store,day.AddDays(1),[],[]);
        offset.Figures.Add(new SalesBreakdown { Orders=2, Payments=2, Collected=10, Returned=10 });
        var missing = new SalesNight(store,day.AddDays(2),[],[]);
        var overview = new NightlyOverview([],new(5,"Brand"),[store],10,missing.Day,1,1,[discounted,offset,missing],day,new());
        Assert.That(overview.Highlights().Select(x => x.Night),Is.EqualTo(new[]{offset,discounted,offset,discounted}));
        Assert.That(offset.OrdersWithoutPayments,Is.False);
        Assert.That(missing.OrdersWithoutPayments,Is.False);
        overview.Breakdown.Missing++;
        Assert.That(overview.Highlights(),Is.Empty);
    }

    [Test]
    public void ChartSeparatesRefundsMissingEvidenceAndCheckedZeros()
    {
        var day = new DateOnly(2026,12,8);
        var refund = new SalesNight(new(10,"Store"),day,[],[]);
        refund.Figures.Add(new SalesBreakdown { Returned=5m, Refunds=1, Methods = { ["CASH"]=-5m } });
        var unknown = new SalesNight(new(11,"Unverified"),day,[],[]);
        var partial = SalesPoint.Create("Day",[refund,unknown]);
        Assert.That(partial.Values.Net,Is.EqualTo(-5m));
        Assert.That(partial.Values.Methods["CASH"],Is.EqualTo(-5m));
        Assert.That(partial.Known,Is.EqualTo(1));
        Assert.That(partial.Nights,Is.EqualTo(2));
        unknown.Figures.Missing++;
        Assert.That(SalesPoint.Create("Day",[refund,unknown]).Values,Is.Null);
    }
    [Test]
    public void MixedDispatchResultsShowAttentionAndTheMostRecentActivity()
    {
        var day = new DateOnly(2020,12,8);
        var first = new NightReceipt(1,10,day,"FileReceived",3,Start,Start.AddHours(1),"file","site",200,null);
        var later = new NightRun(3,100,10,Start,"Preview",3,Start.AddHours(4));
        var night = new SalesNight(new SalesChoice(10,"Camden"),day,[first,first with { Id=2,Status="Rejected" }],[later]);
        Assert.That(night.Tone,Is.EqualTo("attention"));
        Assert.That(night.Summary,Does.Contain("review needed"));
        Assert.That(night.At,Is.EqualTo(later.At));
        Assert.That((night with {Receipts=[], Runs=[]}).At,Is.Null);
        Assert.That(NightLabels.Time(default),Is.EqualTo("Not recorded"));
    }
    const string Headers = "CheckCode,ReceiptCode,TransactionId,Time,TransactionTypeCode,SalesItemDesc,SalesItemPLU,Qty,ListPrice,PricePaid,Tax,Deduction,TenderAmount,TenderTypeCode,MajorGroupDesc,FamilyGroupDesc,SiteLocationCode,TradingDate,Currency";
    const string Sale = "A,receipt-a,t1,15:40:00,SALES_ITEM,\"Bagel,\r\nwith seeds\",375,1,5,5,0.83,0,0,,Breads,Bagels,CAMDEN,2020-12-08,GBP";
    const string Tender = "A,receipt-a,t2,15:40:00,TENDER,,,,0,0,0,0,5,CASH,,,CAMDEN,2020-12-08,GBP";
    const string Refund = "B,receipt-b,t3,15:41:00,TENDER,,,,0,0,0,0,-1,CASH,,,CAMDEN,2020-12-08,GBP";
    static readonly string Sample = Headers+"\r\n"+Sale+"\r\n"+Tender+"\r\n"+Refund+"\r\n";
    static readonly DateTime Start = new(2020,12,8,4,0,0,DateTimeKind.Utc);
    static PosSalesSubmission Receipt(string text,int rows) => new() { BrandId=1, StoreIntegrationId=100, SquareLocationId="L1",
        FourthSiteCode="CAMDEN", TradingDate=DateOnly.FromDateTime(Start), PeriodStartUtc=Start, PeriodEndUtc=Start.AddDays(1), FileName="original.csv",
        PayloadBytes=Encoding.UTF8.GetByteCount(text), PayloadSha256=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
        RowCount=rows, Status="FileReceived", GatewayOrigin="fixture", ClaimedAtUtc=Start.AddDays(1), OutcomeAtUtc=Start.AddDays(1).AddMinutes(1) };

    [Test]
    public void TenderMixAndFreeOrdersDoNotDoubleCount()
    {
        var text = Sample + string.Join("\r\n",new[]{
            Tender.Replace("t2","t4").Replace("5,CASH","2,CARD"),
            Tender.Replace("TENDER,,,,","SERVICE_CHARGE,,TIP,,").Replace("5,CASH","1,CASH"),
            Tender.Replace("TENDER","SERVICE_CHARGE").Replace("5,CASH","0.5,CASH"),
            Sale.Replace("A,receipt","C,receipt").Replace("5,5,0.83,0","5,0,0,5"),
            Tender.Replace("A,receipt","C,receipt").Replace("TENDER","DISC_ITEM").Replace("0,5,CASH","5,0,CASH"),
            Tender.Replace("TENDER","TAB_CLOSE")});
        var b=NightlyPayloadReader.Read(text,Receipt(text,9),"B","cash",1,1).Breakdown;
        Assert.That((b.Orders,b.Payments,b.Refunds,b.Items),(Is.EqualTo((2,2,1,2m))));
        Assert.That((b.Net,b.Methods["CASH"],b.Methods["CARD"],b.Tips,b.Charges,b.Discounts,b.ItemPaid),
            Is.EqualTo((6m,4m,2m,1m,.5m,5m,5m)));
    }

    [Test]
    public void ExactRowsMoneyAndFilteringNeverSubstituteAnotherSnapshot()
    {
        var r = Receipt(Sample,3);
        var f = NightlyPayloadReader.Read(Sample,r,null,null,1,1);
        Assert.That((f.Checks,f.Tenders,f.RefundTenders,f.Vat),(Is.EqualTo((2,4m,-1m,.83m))));
        Assert.That(f.Items[0].Description,Is.EqualTo("Bagel,\r\nwith seeds"));
        Assert.That(NightlyPayloadReader.Read(Sample,r,"B","cash",1,1).Items.Single().Tender,Is.EqualTo("-1"));
        Assert.That(NightlyPayloadReader.Read(Sample.Replace("375","376"),r,null,null,1,1),Is.Null);
        r.RowCount++; Assert.That(NightlyPayloadReader.Read(Sample,r,null,null,1,1),Is.Null);
        r.RowCount--; r.FourthSiteCode="OTHER"; Assert.That(NightlyPayloadReader.Read(Sample,r,null,null,1,1),Is.Null);
        var many = Headers+"\n"+string.Join("\n",Enumerable.Repeat(Tender,41));
        Assert.That(NightlyPayloadReader.Read(many,Receipt(many,41),null,null,2,1).Items.Single().Number,Is.EqualTo(41));
        var filtered=NightlyPayloadReader.Read(many,Receipt(many,41),"A","nothing",1,1);
        Assert.That(filtered.Matches,Is.Zero);
        Assert.That(filtered.SelectedCheck.Rows,Is.EqualTo(41));
        Assert.That(filtered.SelectedCheck.Payments,Is.EqualTo(205m));
        Assert.That(NightlyPayloadReader.Read(Sample,Receipt(Sample,3),"missing",null,1,1).SelectedCheck,Is.Null);
    }

    [Test, Explicit("Set CAMDEN_RECEIPT_CSV to the locally held, reviewed 8 December 2026 file; no network.")]
    public void ActualCamdenReceipt()
    {
        var path = Environment.GetEnvironmentVariable("CAMDEN_RECEIPT_CSV");
        var bytes = File.ReadAllBytes(path!);
        var text = new UTF8Encoding(false,true).GetString(bytes);
        var r = Receipt(text,52); r.TradingDate=new(2026,12,8);
        Assert.That(r.PayloadSha256,Is.EqualTo("0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71"));
        var f = NightlyPayloadReader.Read(text,r,null,null,1,1);
        Assert.That((f.Rows,f.Checks,f.Tenders,f.Vat,f.RefundTenders),Is.EqualTo((52,7,16.60m,2.77m,0m)));
        var snapshot=PosSalesTotals.Capture(r,10,text);
        var restored=PosSalesTotals.Restore(snapshot,r,10);
        Assert.That((restored.Orders,restored.Net,restored.ItemTax,restored.Methods.Values.Sum()),Is.EqualTo((7,16.60m,2.77m,16.60m)));
        Assert.That(PosSalesTotals.Restore(snapshot,r,20),Is.Null);
        Assert.That(f.CheckList.Sum(c=>NightlyPayloadReader.Read(text,r,c.Code,null,1,1).Matches),Is.EqualTo(52));
    }

    [Test]
    public void StateIsBrowserBoundAndCanBeConsumedOnlyOnce()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var states = new DashboardLoginStates(cache); var p = states.Create();
        Assert.That(states.Consume(p.State,states.Create().Browser),Is.False);
        Assert.That(ParallelEnumerable.Range(0,10).Count(_=>states.Consume(p.State,p.Browser)),Is.EqualTo(1));
        var expired = states.Create(); cache.Remove("viewer-login:"+expired.State);
        Assert.That(states.Consume(expired.State,expired.Browser),Is.False);
    }

    [TestCase("viewer","seller","MERCHANT_PROFILE_READ",1,true)]
    [TestCase("sales-app","seller","MERCHANT_PROFILE_READ",1,false)]
    [TestCase("viewer","other","MERCHANT_PROFILE_READ",1,false)]
    [TestCase("viewer","seller","MERCHANT_PROFILE_READ,ORDERS_READ",1,false)]
    [TestCase("viewer","seller","MERCHANT_PROFILE_READ",-1,false)]
    public void SquareMustAttestExactGrant(string app,string merchant,string scopes,int days,bool allowed)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.That(DashboardSquareAccess.Verified("viewer","seller",new RetrieveTokenStatusResponse {ClientId=app,MerchantId=merchant,
            Scopes=scopes.Split(','),ExpiresAt=now.AddDays(days).ToString("O")},now),Is.EqualTo(allowed));
    }

    sealed class FixtureSquare : IDashboardSquareLogin
    {
        public int Calls;
        public Task<string> VerifyCodeAsync(DashboardSquareAccess app,string code,CancellationToken ct)
        { Calls++; return Task.FromResult(code=="fixture-owner" ? "seller" : "unknown"); }
    }
    sealed class Cookies(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        readonly CookieContainer jar = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var cookie = jar.GetCookieHeader(request.RequestUri);
            if (cookie.Length > 0) request.Headers.Add("Cookie",cookie);
            var reply=await base.SendAsync(request,ct);
            if (reply.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var value in values) jar.SetCookies(request.RequestUri,value);
            return reply;
        }
    }
    [Test]
    public async Task RealPortalRoutesIsolateTheSellerAndNeverChangeSalesCredentials()
    {
        using var sql = new SqliteConnection("Data Source=:memory:"); await sql.OpenAsync();
        var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(sql).Options;
        await using var db = new FourthPipelineContext(options); await db.Database.EnsureCreatedAsync();
        db.Brands.AddRange(new Brand{Id=1,Name="Bagel fixture",Active=true},new Brand{Id=2,Name="Secret other brand",Active=true});
        db.Stores.AddRange(new Store{Id=10,BrandId=1,Name="Camden fixture"},new Store{Id=20,BrandId=2,Name="Secret other store"});
        db.StoreIntegrations.AddRange(new StoreIntegration{Id=100,StoreId=10},new StoreIntegration{Id=200,StoreId=20});
        db.SquareOAuthApplications.Add(new(){Id=1,Active=true,ApplicationId="sales-app",Name="sales",Environment="Production",ClientSecret="fixture",RedirectUri="https://fixture/oauthredirect/accept"});
        var credential = new BaseCredential {BrandId=1,Active=true,CredentialType=CredentialTypes.SquareApi,ClientId="sales-app",
            BaseEndpoint=SquareOAuthEnvironment.ProductionBaseUrl,LatestAccessToken="unchanged-fixture",RefreshToken="unchanged-refresh",
            SupplimentalData2=SquareOAuthTokenMetadata.Serialize(new(){SquareOAuthApplicationId=1,SquareEnvironment="Production",SquareMerchantId="seller"})};
        db.CredentialsPool.Add(credential);
        var receipt=Receipt(Sample,3); db.PosSalesSubmissions.Add(receipt);
        var foreign=Receipt(Sample,3); foreign.BrandId=2; foreign.StoreIntegrationId=200; db.PosSalesSubmissions.Add(foreign);
        PipelineRunRecord snapshot(string text) => new(){ BrandId=1, StoreId=10,StoreIntegrationId=100,SquareLocationId="L1",FourthLocationCode="CAMDEN",
            DataType="SquareDailyReconciliation", SourceSystem="Square",TargetSystem="Fourth",Status="Preview",RowCount=3,TransactionDate=Start.Date,
            PeriodStartUtc=Start,PeriodEndUtc=Start.AddDays(1),PayloadFormat="csv",Payload=text };
        var original=snapshot(Sample); db.PipelineRunRecords.Add(original); db.PipelineRunRecords.Add(snapshot(Sample.Replace("375","376")));
        var empty = snapshot(null); empty.DataType="SalesCsv"; empty.Status="SkippedNoData"; empty.RowCount=0; empty.TransactionDate=Start.Date.AddDays(1);
        db.PipelineRunRecords.Add(empty); await db.SaveChangesAsync();
        var fake = new FixtureSquare();
        using var host = Host.CreateDefaultBuilder().ConfigureLogging(b=>b.ClearProviders()).ConfigureWebHostDefaults(w=>{
            w.UseSetting(WebHostDefaults.ApplicationKey,typeof(Startup).Assembly.GetName().Name)
                .UseTestServer()
                .ConfigureAppConfiguration(c=>c.AddInMemoryCollection(new Dictionary<string,string>{
                    ["StaticAdmin:Username"]="fixture",["StaticAdmin:PasswordHash"]=Convert.ToHexString(SHA256.HashData("local-fixture-only"u8)),["DataProtection:KeysDirectory"]=Path.GetTempPath(),
                    ["DashboardSquare:ClientId"]="viewer",["DashboardSquare:ClientSecret"]="fixture",["DashboardSquare:RedirectUri"]="https://fixture/dashboard-access/callback"}))
                .UseStartup<Startup>().ConfigureServices(s=> {s.AddDataProtection().UseEphemeralDataProtectionProvider();
                    s.AddScoped(_=>new FourthPipelineContext(options));s.AddSingleton<IDashboardSquareLogin>(fake);});
        }).Build();
        await host.StartAsync();
        try {
            using var client = new HttpClient(new Cookies(host.GetTestServer().CreateHandler())){BaseAddress=new Uri("https://fixture.example")};
            string merchantLogin=null;
            async Task<string> Begin(){
                var login = await client.GetStringAsync("/dashboard-access");
                merchantLogin ??= login;
                var anti=Regex.Match(login,"name=\"__RequestVerificationToken\"[^>]+value=\"([^\"]+)\"").Groups[1].Value;
                var start=await client.PostAsync("/dashboard-access/start",new FormUrlEncodedContent(new Dictionary<string,string>{{"__RequestVerificationToken",anti}}));
                Assert.That(start.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));
                var target=start.Headers.Location; Assert.That(target.Host,Is.EqualTo("connect.squareup.com"));
                var query=QueryHelpers.ParseQuery(target.Query);
                Assert.That((query["client_id"].ToString(),query["scope"].ToString(),query["session"].ToString()),Is.EqualTo(("viewer","MERCHANT_PROFILE_READ","false")));
                return query["state"].ToString();
            }
            Assert.That((await client.GetAsync("/NightlySales")).Headers.Location?.AbsolutePath,Is.EqualTo("/dashboard-access"));
            var state=await Begin();
            Assert.That((await client.GetAsync("/dashboard-access/callback?state="+state+"&error=access_denied")).StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(fake.Calls,Is.Zero);
            state=await Begin();
            var callback="/dashboard-access/callback?state="+state+"&code=fixture-owner";
            Assert.That((await client.GetAsync(callback)).StatusCode,Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That((await client.GetAsync(callback)).StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(fake.Calls,Is.EqualTo(1));
            var home=await client.GetStringAsync("/NightlySales?until=2020-12-10");
            foreach(var s in new[]{"Camden fixture","File received by Fourth","No run recorded","No sales found"}) Assert.That(home,Does.Contain(s));
            Assert.That(home,Does.Not.Contain("Secret other"));
            var oneDay = await client.GetStringAsync("/NightlySales?storeId=10&from=2020-12-08&until=2020-12-08");
            Assert.That(WebUtility.HtmlDecode(oneDay), Does.Contain("£4.00").And.Contain("1 verified file").And.Not.Contain("Secret other"));
            var excluded = await client.GetStringAsync("/NightlySales?from=2020-12-09&until=2020-12-09");
            Assert.That(WebUtility.HtmlDecode(excluded), Does.Contain("£0.00").And.Not.Contain("£4.00"));
            var noRuns=await client.GetStringAsync("/NightlySales?from=2020-12-10&until=2020-12-10");
            Assert.That(noRuns,Does.Contain("No verified deliveries").And.Not.Contain("sales-kpis"));
            Assert.That(home,Does.Contain("Partial totals").And.Contain("Last 30 days"));
            Assert.That(oneDay,Does.Not.Contain("Partial totals"));
            static System.Text.Json.JsonElement Series(string html)
            {
                var data = Regex.Match(html,"data-series=\"([^\"]+)\"").Groups[1].Value;
                return System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(WebUtility.HtmlDecode(data));
            }
            var points = Series(home).GetProperty("days");
            Assert.That(points.GetArrayLength(),Is.EqualTo(7));
            Assert.That(points[4].GetProperty("values").GetProperty("net").GetDecimal(),Is.EqualTo(4m));
            Assert.That(points[4].GetProperty("values").GetProperty("basket").GetDecimal(),Is.EqualTo(1m));
            Assert.That(points[5].GetProperty("values").GetProperty("basket").ValueKind,Is.EqualTo(System.Text.Json.JsonValueKind.Null));
            Assert.That(home,Does.Contain("Most refunded").And.Contain("Nightly highlights"));
            Assert.That(noRuns,Does.Not.Contain("Nightly highlights"));
            Assert.That(points[5].GetProperty("values").GetProperty("net").GetDecimal(),Is.Zero);
            Assert.That(points[6].GetProperty("values").ValueKind,Is.EqualTo(System.Text.Json.JsonValueKind.Null));
            Assert.That(Series(oneDay).GetProperty("days")[0].GetProperty("url").GetString(),Does.Contain("storeId=10").And.Contain("day=2020-12-08"));
            Assert.That(noRuns,Does.Contain("Delivery coverage").And.Not.Contain("data-series="));
            db.Stores.AddRange(Enumerable.Range(31,10).Select(i=>new Store { Id=i, BrandId=1, Name="A store "+i }));
            await db.SaveChangesAsync();
            var all=await client.GetStringAsync("/NightlySales?from=2020-12-08&until=2020-12-08");
            var second=await client.GetStringAsync("/NightlySales?from=2020-12-08&until=2020-12-08&page=2");
            foreach (var html in new[]{all,second})
                Assert.That(WebUtility.HtmlDecode(html), Does.Contain("£4.00").And.Contain("All 11 stores").And.Not.Contain("Secret other"));
            Assert.That(Regex.Matches(all,"data-night=").Count,Is.EqualTo(10));
            Assert.That(Regex.Matches(second,"data-night=").Count,Is.EqualTo(1));
            Assert.That(Series(second).GetProperty("stores").GetArrayLength(),Is.EqualTo(11));
            Assert.That(Series(all).GetProperty("days")[0].GetProperty("known").GetInt32(),Is.EqualTo(1));
            Assert.That(WebUtility.HtmlDecode(second),Does.Contain("data-label=\"Net collected\">£4.00"));
            static string Link(string html,string target)
            {
                var match=Regex.Matches(html,"href=\"([^\"]+)\"").Select(m=>WebUtility.HtmlDecode(m.Groups[1].Value))
                    .First(u=>u.StartsWith(target,StringComparison.Ordinal));
                Assert.That(match,Does.Contain("from=2020-12-08").And.Contain("until=2020-12-08"));
                return match;
            }
            var nightHtml=await client.GetStringAsync(Link(second,"/NightlySales/Night?"));
            var emptyNight=await client.GetStringAsync("/NightlySales/Night?storeId=10&day=2020-12-10");
            Assert.That(emptyNight,Does.Contain("No verified deliveries").And.Contain("No dispatch recorded")
                .And.Contain("No nightly run recorded").And.Not.Contain("sales-kpis"));
            Assert.That(nightHtml,Does.Contain("Fourth delivery").And.Contain("Worker history").And.Contain("View orders and items"));
            var dispatchHtml=await client.GetStringAsync(Link(nightHtml,"/NightlySales/Dispatch"));
            var backHtml=await client.GetStringAsync(Link(dispatchHtml,"/NightlySales/Night?"));
            var backUrl=Link(backHtml,"/NightlySales?");
            Assert.That(backUrl,Does.Contain("page=2").And.Not.Contain("storeId="));
            Assert.That(await client.GetStringAsync(backUrl),Does.Contain("Store page 2 of 2"));
            Assert.That(Link(await client.GetStringAsync(Link(oneDay,"/NightlySales/Night?")),"/NightlySales?"),
                Does.Contain("storeId=10"));
            foreach(var dates in new[]{"from=2020-12-09&until=2020-12-08","from=2020-11-01&until=2020-12-02"})
                Assert.That((await client.GetAsync("/NightlySales?"+dates)).StatusCode,Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(home,Does.Contain("data-night=\"received\"").And.Contain("data-night=\"empty\"").And.Contain("data-night=\"missing\""));
            Assert.That(home,Does.Contain("page=1").And.Contain("Latest week"));
            var detail=await client.GetStringAsync("/NightlySales/Dispatch/"+receipt.Id+"?check=A");
            Assert.That(detail,Does.Contain("Bagel,")); Assert.That(detail,Does.Contain("375")); Assert.That(detail,Does.Not.Contain("376"));
            var refundHtml = await client.GetStringAsync("/NightlySales/Dispatch/"+receipt.Id+"?check=B&search=absent");
            Assert.That(WebUtility.HtmlDecode(refundHtml),Does.Contain("-£1.00").And.Contain("No matching rows")
                .And.Not.Contain("£4.00").And.Not.Contain("Bagel,"));
            Assert.That(WebUtility.HtmlDecode(detail),Does.Contain("£5.00").And.Contain("£0.83").And.Not.Contain("£4.00"));
            foreach(var path in new[]{"/NightlySales?brandId=2","/NightlySales?storeId=20","/NightlySales/Night?storeId=20&day=2020-12-08","/NightlySales/Dispatch/"+foreign.Id})
                Assert.That((await client.GetAsync(path)).StatusCode,Is.EqualTo(HttpStatusCode.NotFound),path);
            Assert.That((await client.GetAsync("/SquareMerchantStatus")).Headers.Location?.AbsolutePath,Is.EqualTo("/Access/Login"));
            credential.Active=false; await db.SaveChangesAsync();
            Assert.That((await client.GetAsync("/NightlySales/Dispatch/"+receipt.Id)).StatusCode,Is.EqualTo(HttpStatusCode.NotFound));
            credential.Active=true;
            var duplicate=new BaseCredential {BrandId=2,Active=true,CredentialType=CredentialTypes.SquareApi,ClientId=credential.ClientId,
                BaseEndpoint=credential.BaseEndpoint,SupplimentalData2=credential.SupplimentalData2};
            db.CredentialsPool.Add(duplicate); await db.SaveChangesAsync();
            Assert.That((await client.GetAsync("/NightlySales")).StatusCode,Is.EqualTo(HttpStatusCode.NotFound));
            db.CredentialsPool.Remove(duplicate);
            original.Payload="damaged"; await db.SaveChangesAsync();
            var withheld = await client.GetStringAsync("/NightlySales?until=2020-12-08");
            Assert.That(withheld,Does.Contain("Totals withheld").And.Contain("Stores needing attention").And.Contain("Camden fixture")
                .And.Not.Contain("data-series="));
            Assert.That(await client.GetStringAsync("/NightlySales?until=2020-12-08&page=2"),
                Does.Contain("data-night=\"attention\"").And.Contain("totals unavailable"));
            Assert.That(await client.GetStringAsync("/NightlySales/Dispatch/"+receipt.Id),Does.Contain("Exact item detail unavailable"));
            var saved = PosSalesTotals.Capture(receipt,10,Sample);
            var otherSaved = PosSalesTotals.Capture(foreign,20,Sample);
            db.PosSalesSubmissionTotals.AddRange(saved,otherSaved);
            original.Payload=null;
            await db.SaveChangesAsync();
            foreach (var url in new[]{"/NightlySales?storeId=10&until=2020-12-08","/NightlySales/Night?storeId=10&day=2020-12-08",
                         "/NightlySales/Dispatch/"+receipt.Id})
            {
                var report=WebUtility.HtmlDecode(await client.GetStringAsync(url));
                Assert.That(report,Does.Contain("£4.00").And.Contain("£1.00").And.Contain("£0.83").And.Not.Contain("with seeds"));
            }
            Assert.That((await client.GetAsync("/NightlySales/Dispatch/"+foreign.Id)).StatusCode,Is.EqualTo(HttpStatusCode.NotFound));
            saved.PaymentMethodsJson="{}";
            await db.SaveChangesAsync();
            Assert.That(await client.GetStringAsync("/NightlySales?until=2020-12-08"),Does.Contain("Totals withheld"));
            saved.PaymentMethodsJson="{\"CASH\":4}";
            receipt.Status="Rejected";
            await db.SaveChangesAsync();
            Assert.That(await client.GetStringAsync("/NightlySales?until=2020-12-08"),Does.Not.Contain("sales-kpis"));
            receipt.Status="FileReceived";
            db.PosSalesReviews.Add(new PosSalesReview {SubmissionId=receipt.Id,Revision=1,Decision=PosSalesReviewDecision.ImportConfirmed,
                ActorId="fixture",FourthReference="fixture-reference",ChangelogNote="fixture"});
            await db.SaveChangesAsync();
            Assert.That(await client.GetStringAsync("/NightlySales/Night?storeId=10&day=2020-12-08"),Does.Contain("Import confirmed"));
            var anti=Regex.Match(home,"name=\"__RequestVerificationToken\"[^>]+value=\"([^\"]+)\"").Groups[1].Value;
            Assert.That((await client.PostAsync("/NightlySales/Logout",new FormUrlEncodedContent(new Dictionary<string,string>{{"__RequestVerificationToken",anti}}))).StatusCode,Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That((await client.GetAsync("/NightlySales")).Headers.Location?.AbsolutePath,Is.EqualTo("/dashboard-access"));
            var unknown=await Begin();
            Assert.That((await client.GetAsync("/dashboard-access/callback?state="+unknown+"&code=unknown")).StatusCode,Is.EqualTo(HttpStatusCode.Forbidden));
            var unchanged=await db.CredentialsPool.AsNoTracking().SingleAsync();
            Assert.That((unchanged.LatestAccessToken,unchanged.RefreshToken),Is.EqualTo(("unchanged-fixture","unchanged-refresh")));
            Assert.That(await db.BackupCredentials.CountAsync(),Is.Zero);
            using var admin = new HttpClient(new Cookies(host.GetTestServer().CreateHandler())){BaseAddress=client.BaseAddress};
            var form=await admin.GetStringAsync("/Access/Login");
            var adminAnti=Regex.Match(form,"name=\"__RequestVerificationToken\"[^>]+value=\"([^\"]+)\"").Groups[1].Value;
            var signed=await admin.PostAsync("/Access/Login",new FormUrlEncodedContent(new Dictionary<string,string>{
                {"Username","fixture"},{"Password","local-fixture-only"},{"__RequestVerificationToken",adminAnti}}));
            Assert.That(signed.StatusCode,Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(await admin.GetStringAsync("/NightlySales?brandId=2"),Does.Contain("Secret other store"));
            var setup = await admin.GetStringAsync("/ClientSetup");
            Assert.That(setup,Does.Contain("data-nav-toggle").And.Contain("record-search").And.Contain("View nightly sales"));
            Assert.That(setup,Does.Not.Contain("01 Jan 0001").And.Contain("square-official.png"));
            Assert.That(await admin.GetStringAsync("/"),Does.Contain("/square/connect").And.Contain("Nightly sales dashboard"));
            if (Environment.GetEnvironmentVariable("PORTAL_RENDER_FIXTURES") == "1")
            {
                var folder = Directory.CreateDirectory(Path.Combine(TestContext.CurrentContext.WorkDirectory,"portal-fixtures"));
                File.WriteAllText(Path.Combine(folder.FullName,"Access-Login.html"),form);
                foreach (var path in new[]{"ClientSetup","SquareMerchantStatus","SquareDailySales","PosSalesSubmissions","PipelineRunRecords","PipelineEventLogs","square/connect",""})
                {
                    var html = await admin.GetStringAsync("/"+path);
                    File.WriteAllText(Path.Combine(folder.FullName,(path == "" ? "Home" : path.Replace("/","-"))+".html"),html);
                }
                File.WriteAllText(Path.Combine(folder.FullName,"NightlySales.html"),home);
                File.WriteAllText(Path.Combine(folder.FullName,"TradingDay.html"),nightHtml);
                File.WriteAllText(Path.Combine(folder.FullName,"MissingNight.html"),emptyNight);
                File.WriteAllText(Path.Combine(folder.FullName,"MerchantLogin.html"),merchantLogin);
                File.WriteAllText(Path.Combine(folder.FullName,"Empty.html"),noRuns);
                File.WriteAllText(Path.Combine(folder.FullName,"OneDay.html"),oneDay);
                File.WriteAllText(Path.Combine(folder.FullName,"Dispatch.html"),detail);
            }
            var settings=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string>{
                ["DashboardSquare:ClientId"]="sales-app",["DashboardSquare:ClientSecret"]="fixture",
                ["DashboardSquare:RedirectUri"]="https://fixture/dashboard-access/callback"}).Build();
            Assert.That(await new DashboardSquareAccess(db,settings).ConfiguredAsync(default),Is.False);
        } finally { await host.StopAsync(); }
    }
}
