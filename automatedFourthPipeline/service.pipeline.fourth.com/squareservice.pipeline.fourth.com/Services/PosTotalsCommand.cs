using System;
using System.Linq;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using Microsoft.EntityFrameworkCore;

namespace squareservice.pipeline.fourth.com.Services;

// Offline maintenance only. Never starts Quartz or makes a gateway request.
internal static class PosTotalsCommand
{
    public static async Task<int> Run(string[] args)
    {
        if (args.Length is < 2 or > 51 || args[0] is not ("--pos-totals-check" or "--pos-totals-insert") ||
            args.Skip(1).Any(x => !int.TryParse(x, out int id) || id <= 0)) return 2;
        try
        {
            await using var db = new FourthPipelineContext();
            foreach (var id in args.Skip(1).Select(int.Parse).Distinct())
            {
                var r = await db.PosSalesSubmissions.AsNoTracking().Include(x => x.StoreIntegration).ThenInclude(x => x.Store)
                    .SingleAsync(x => x.Id == id && x.Status == "FileReceived" && x.StoreIntegration.Store.BrandId == x.BrandId);
                int store = r.StoreIntegration.StoreId;
                var saved = await db.PosSalesSubmissionTotals.AsNoTracking().SingleOrDefaultAsync(x => x.SubmissionId == id);
                if (saved == null)
                {
                    await foreach (var csv in PosSalesTotals.Candidates(db,r,store).AsAsyncEnumerable())
                    {
                        if (NightlyPayloadReader.Read(csv,r,null,null,1,1) == null) continue;
                        saved = PosSalesTotals.Capture(r,store,csv);
                        db.PosSalesSubmissionTotals.Add(saved);
                        break;
                    }
                }
                var b = PosSalesTotals.Restore(saved,r,store);
                if (b == null) { Console.Error.WriteLine($"No verified totals for receipt {id}."); return 3; }
                Console.WriteLine($"Receipt {id}: {db.Entry(saved).State}, orders={b.Orders}, net={b.Net:F2}");
            }
            if (args[0] == "--pos-totals-insert") Console.WriteLine($"Inserted: {await db.SaveChangesAsync()}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); return 1; }
    }
}
