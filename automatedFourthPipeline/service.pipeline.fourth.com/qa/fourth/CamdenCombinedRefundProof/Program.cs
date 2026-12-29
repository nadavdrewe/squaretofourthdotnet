using Square;

using com.fourth.pipeline.pos.Model;



using domain.pipeline.fourth.com.Enums;
using CsvHelper;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using domain.pipeline.fourth.com.Services.Fourth;
using Microsoft.EntityFrameworkCore;
using square.pipeline.fourth.com.Services;

var step="init";
try {
    using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var ct=limit.Token;
    const string loc="LCHAV2HR43WPG";
    var cs=Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext");
    await using var db=new ProofContext(cs);
    await db.Database.OpenConnectionAsync(ct);
    await db.Database.ExecuteSqlRawAsync("SELECT TOP 0 * INTO #PilotCP FROM dbo.SquareRefundCheckpoints; SELECT TOP 0 * INTO #PilotObs FROM dbo.SquareRefundObservations;",ct);
    if(db.Model.FindEntityType(typeof(SquareRefundCheckpoint)).GetTableName()!="#PilotCP" ||
        db.Model.FindEntityType(typeof(SquareRefundObservation)).GetTableName()!="#PilotObs")throw new Exception();
    step="grants";
    var grant=await SquareWorkerOAuthProbe.BrandCredentials(db,6).AsNoTracking().SingleAsync(ct);
    var meta=SquareOAuthTokenMetadata.FromStoredValue(grant.SupplimentalData2);
    var token=SquareOAuthSecretStorage.FromEnvironment().ReadAccessToken(grant);
    var origin=SquareOAuthEnvironment.ProductionBaseUrl;
    if(meta.SquareMerchantId!="MLQEAGBFY878C" || grant.BaseEndpoint!=origin || meta.SquareEnvironment!="Production" || !meta.SquareScopes.Contains("INVENTORY_READ")) throw new Exception();
    var status=await SquareOAuthGrantValidator.RetrieveStatusAsync(origin,token,ct);
    if(status.ClientId!=grant.ClientId || status.MerchantId!=meta.SquareMerchantId || !status.Scopes.Contains("INVENTORY_READ") ||
        SquareOAuthReadScopes.MissingSalesScopes(status.Scopes).Length!=0) throw new Exception();
    await new SquareOAuthGrantValidator().RequireInventoryReadAsync(token,loc,ct);
    Console.WriteLine("Verified Pipeline.London Camden production sales + inventory read");
    var clock=new SquareSalesTradingClock("Europe/London",new TimeOnly(4,0));
    var intake=new SquareRefundIntake(db,new RefundsService(token,origin));
    var day=new DateOnly(2026,12,4);
    var (start,end)=clock.Window(day);
    step="scope";
    if(!await db.SquareStoreConfigs.AsNoTracking().AnyAsync(x=>x.Active&&x.LocationId==loc&&x.StoreIntegration.Id==2&&x.StoreIntegration.Store.BrandId==6,ct))throw new Exception();
    step="scan";
    var scan=await intake.ScanAsync(6,2,meta.SquareMerchantId,loc,start,end,ct);
    Console.WriteLine($"refunds: {scan.Listed} conflicts {scan.Conflicts} deferred {scan.Deferred}");
    step="sales";
    // Pinned historical catalogue correction only; no substitute stock evidence, order or money.
    var correction = System.Text.Json.JsonSerializer.Deserialize<SquareHistoricalCategoryCorrection>(
        await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"retail-category.json"),ct));
    if(correction.MerchantId!=meta.SquareMerchantId || correction.LocationId!=loc || scan.Listed!=2 ||
       scan.Conflicts!=0 || scan.Deferred!=0) throw new InvalidOperationException();
    var receipts = new Dictionary<string,string>();
    async Task<SquareToFourthCSVGenerator> Gather(string host, string bearer, Location location,
        SquareSalesTradingClock trading, DateTime from, DateTime to, CancellationToken cancel)
    {
        if (location.Id!=loc || location.MerchantId!=meta.SquareMerchantId || from!=start || to!=end ||
            host!=origin || bearer!=token) throw new InvalidOperationException();
        var gen=new SquareToFourthCSVGenerator(bearer,host);
        await gen.GatherDataForBrand().WaitAsync(cancel);
        gen._squareBrandSalesDataset.CategoryCorrection=correction;
        var outcome=await gen.GatherDataForLocation(from,to,location,trading,true,cancel);
        if(outcome.DataGatherResult!=DataGatherResult.Complete)throw new InvalidOperationException();
        var data=gen._squareLocationDatasets.Single();
        var v=correction;
        using var reader=new SquareNightlyRefundReadSource(bearer,loc,true);
        if(data.orders.Count()!=4 || data.refundsForOrders.Count()!=2)throw new InvalidOperationException();
        foreach(var r in data.refundsForOrders.OrderBy(r=>r.CreatedAt))
        {
            var pay=await reader.ReadPaymentAsync(r.PaymentId,cancel);
            var original=await reader.ReadOrderAsync(pay.OrderId,cancel);
            var returned=await reader.ReadOrderAsync(r.OrderId,cancel);
            var moves=await reader.ReadStockAsync(r,returned,cancel);
            var item=original.LineItems.Single();
            Console.WriteLine($"Receipt={pay.ReceiptNumber} version={item.CatalogVersion} movements=" +
                string.Join(", ",moves.Select(m=>$"{m.FromState}->{m.ToState}:{m.Quantity} recorded={m.CreatedAt}")));
            if(pay.ReceiptNumber is not ("aw6w" or "SkAz") || pay.SourceType!="CASH" ||
                pay.TotalMoney.Amount!=100 || r.AmountMoney.Amount!=100 || pay.RefundIds.Contains(r.Id)!=true ||
                v.VariationId!=item.CatalogObjectId || v.Version!=item.CatalogVersion ||
                item.TotalTaxMoney.Amount!=17 || pay.LocationId!=loc) throw new InvalidOperationException();
            var id = "RV-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{loc.Length}:{loc}{r.Id.Length}:{r.Id}check")))[..43];
            if(receipts.TryGetValue(id,out var prior) && prior!=pay.ReceiptNumber) throw new InvalidOperationException();
            receipts[id]=pay.ReceiptNumber;
        }
        return gen;
    }
    byte[] previous=null;
    IReadOnlyList<SquareRefundStockProof> previousStock=null;
    for(int run=1;run<=2;run++)
    {
        step="preview "+run;
        var result=await SquarePosSalesPreview.BuildAsync(db,6,2,"Production",day,new TimeOnly(4,0),
            DateTimeOffset.UtcNow,ct,gatherSales:Gather,includeDailyRefunds:true);
        var bytes=result.Payload;
        var holds=result.Holds;
        var evidence=result.Evidence;
        Console.WriteLine($"Pass {run}: {result.Rows} rows; holds={string.Join(",",holds)}; "+
            $"unclassified={result.Groups.UnclassifiedRows} detail={result.DetailIssues} tender={result.TenderIssues} raw={evidence.RawIssueCount}");
        if(result.Provisional || result.LocationId!=loc || result.RefundTenders!=2 || holds.Count!=0 ||
            result.Groups.UnclassifiedRows!=0 || result.Rows!=16 || result.TenderIssues!=0 || result.DetailIssues!=0 ||
            evidence.RawIssueCount!=0 || evidence.CsvRefundIssueCount!=0 || previous!=null&&!previous.SequenceEqual(bytes))
            throw new InvalidOperationException();
        if (result.StockProof.Count != 3 || result.StockProof.Select(x=>x.Movement.AdjustmentId).Distinct().Count()!=3 ||
            previousStock!=null && !previousStock.SequenceEqual(result.StockProof))
            throw new InvalidOperationException("Changed stock adjustment or original sale line.");
        previousStock=result.StockProof;
        previous=bytes;
        step="csv";
        using var parse=new CsvReader(new StringReader(Encoding.UTF8.GetString(bytes)),CultureInfo.InvariantCulture);
        var parsed=parse.GetRecords<TransactionDatasetRow>().ToArray();
        var hash=Convert.ToHexString(SHA256.HashData(bytes));
        var totals=NightlyPayloadReader.Read(Encoding.UTF8.GetString(bytes),new PosSalesSubmission{PayloadBytes=bytes.Length,PayloadSha256=hash,RowCount=parsed.Length,TradingDate=day,FourthSiteCode="CAMDEN"},null,null,1,1);
        if(parsed.Length!=16 || parsed.GroupBy(r=>r.CheckCode).Count()!=4 || parsed.Any(x=>x.TradingDate!="2026-12-04"||x.SiteLocationCode!="CAMDEN"||x.RevenueCentreCode!="CAMDEN") ||
           parsed.Count(x=>x.TransactionTypeCode=="TENDER" && x.TenderAmount==1 && x.TenderTypeCode=="CASH")!=2 ||
           parsed.Count(x=>x.TransactionTypeCode=="TENDER" && x.TenderAmount==-1 && x.TenderTypeCode=="CASH")!=2 ||
           parsed.Count(x=>x.TransactionTypeCode=="SALES_ITEM"&&x.Tax==.17m&&x.PricePaid==1)!=2 ||
           parsed.Count(x=>x.TransactionTypeCode.StartsWith("VOID_")&&x.Tax==-.17m&&x.PricePaid==-1)!=2 ||
           evidence.CsvStatus(false,parsed.Length,holds)!=SquareDailyCsvStatus.Reconciled || totals==null)throw new Exception();
        Console.WriteLine($"CSV validated; SHA256={hash}; dashboard checks={totals.Checks} net tenders={totals.Tenders} VAT={totals.Vat}");
        var snapshot = System.Text.Json.JsonSerializer.Serialize(new
        {
            Environment = "Production", result.Provisional, result.TimeZone, Cutover = "04:00", PayloadSha256 = hash,
            result.MappingSha256, result.Holds, result.Evidence, result.InferredSkips
        });
        if (!SquareDailySalesDispatchReview.IsMatchingApiSnapshot(snapshot, result.Rows, result.MappingSha256, hash) ||
            result.InferredSkips.Count != 1 || result.InferredSkips.Single().VariationId != correction.VariationId ||
            result.InferredSkips.Single().Quantity != 1) throw new InvalidOperationException();
        var skipRecord=result.InferredSkips.Single();
        var linked=result.StockProof.Single(p=>p.Movement.AdjustmentId==skipRecord.AdjustmentId);
        var skipCheck="RV-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{loc.Length}:{loc}{skipRecord.RefundId.Length}:{skipRecord.RefundId}check")))[..43];
        if (receipts[skipCheck]!="SkAz" || linked.ReturnOrderId!=skipRecord.ReturnOrderId ||
            linked.Movement.RefundId!=skipRecord.RefundId || linked.Movement.ToState!="RETURNED_BY_CUSTOMER" ||
            result.StockProof.Count(p=>p.Movement.RefundId==skipRecord.RefundId)!=1)
            throw new InvalidOperationException("Follow-up record belongs to the wrong refund.");
        Console.WriteLine("API snapshot passed; 3 verified adjustments, follow-up bound to SkAz only.");
        var items=parsed.Where(x=>x.TransactionTypeCode is "SALES_ITEM" or "VOID_ITEM" or "VOID_ERROR").ToArray();
        if(items.Length!=4 || items.Any(x=>x.MajorGroupDesc!=correction.Group || x.FamilyGroupDesc!=correction.Group ||
            x.SalesItemPLU!=correction.Sku) || receipts.Count!=2 || receipts.Values.Distinct().Count()!=2)
            throw new InvalidOperationException();
        foreach(var (id,receipt) in receipts)
        {
            var line=items.Single(x=>x.CheckCode==id);
            Console.WriteLine($"{receipt}: {line.TransactionTypeCode} qty={line.Qty} group={line.MajorGroupDesc} paid={line.PricePaid} VAT={line.Tax}");
            bool skip=receipt=="SkAz";
            if(line.TransactionTypeCode!=(skip?"VOID_ERROR":"VOID_ITEM") || line.Qty!=(skip?"0":"-1"))
                throw new InvalidOperationException();
        }
    }
    return 0;
} catch (Exception ex) {
    if(ex is InvalidDataException && ex.Message.All(char.IsAsciiLetterOrDigit))Console.WriteLine(ex.Message);
    Console.WriteLine("Stopped: "+step+" "+ex.GetType().Name+" "+ex.InnerException?.GetType().Name);
    Console.WriteLine(string.Join("\n",ex.StackTrace?.Split('\n').Where(x=>x.Contains(".cs:line")).Take(5)??[])); return 1;
}
sealed class ProofContext(string cs) : FourthPipelineContext {
    protected override void OnConfiguring(DbContextOptionsBuilder b)=>b.UseSqlServer(cs);
    protected override void OnModelCreating(ModelBuilder b) {
        base.OnModelCreating(b);
        b.Entity<SquareRefundCheckpoint>().ToTable("#PilotCP");
        b.Entity<SquareRefundObservation>().ToTable("#PilotObs");
    }
    public override Task<int> SaveChangesAsync(bool accept,CancellationToken ct=default) {
        if(ChangeTracker.Entries().Any(x=>x.State!=EntityState.Unchanged &&
             x.Entity is not (SquareRefundCheckpoint or SquareRefundObservation)))throw new Exception("Outside temp table");
        return base.SaveChangesAsync(accept,ct);
    }
}
