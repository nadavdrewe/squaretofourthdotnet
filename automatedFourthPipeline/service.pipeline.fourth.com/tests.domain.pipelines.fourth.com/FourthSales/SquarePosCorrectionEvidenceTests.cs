using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquarePosCorrectionEvidenceTests
    {
        private const string Header = "SiteLocationCode,TradingDate,RevenueCentreCode,UnitId,TransactionId,CheckCode,Time," +
            "RecordActivityCode,TransactionTypeCode,TransactionStartEnd,TenderTypeCode,SalesItemGUID,SalesItemPLU,DeductionCode,MajorGroupDesc,FamilyGroupDesc,PricePaid\n";
        private const string Start = "001,2026-04-18,004,,open,c1,10:01:00,1,TAB_OPEN,1,,,,,,,0\n";
        private const string Sale = "001,2026-04-18,004,,item,c1,10:02:00,2,SALES_ITEM,0,,line-a,PLU1,,Food,Bagels,1.00\n";
        private const string Tender = "001,2026-04-18,004,,tender,c1,10:03:00,3,TENDER,0,CARD,,,,,,1.00\n";
        private const string End = "001,2026-04-18,004,,close,c1,10:04:00,4,TAB_CLOSE,2,,,,,,,1.00\n";
        private static readonly byte[] Prior = Bytes(Header + Start + Sale + Tender + End);
        private static string RecordedHash => Convert.ToHexString(SHA256.HashData(Prior));

        [Test]
        public void SeparatesUnchangedAndChangedRowsWithoutTreatingTenderOrderAsIdentity()
        {
            var report = SquarePosCorrectionEvidence.Compare(RecordedHash, Prior,
                Bytes(Header + Start + Sale.Replace("1.00", "2.00") + Tender.Replace("1.00", "2.00") + End));
            report.Unchanged.ShouldBe(2);
            report.Changed.ShouldBe(2);
            report.IdentityReview.ShouldBe(1);
            report.Sample.Single(x => x.TransactionId == "tender").Difference.ShouldBe("ChangedIdentityUnproven");
            report.Sample.Single(x => x.TransactionId == "item").Difference.ShouldBe("Changed");
        }

        [Test]
        public void IdentifiesMissingAndAddedIdentifiersAndHoldsAnExistingIdReusedForAnotherLine()
        {
            var replacement = Sale.Replace(",item,", ",different-id,");
            var moved = SquarePosCorrectionEvidence.Compare(RecordedHash, Prior, Bytes(Header + Start + replacement + Tender + End));
            moved.Added.ShouldBe(1);
            moved.Missing.ShouldBe(1);
            moved.IdentityReview.ShouldBe(1);
            moved.Sample.Single(x => x.TransactionId == "different-id").Difference.ShouldBe("AddedWithPriorIdentity");
            var reused = SquarePosCorrectionEvidence.Compare(RecordedHash, Prior,
                Bytes(Header + Start + Sale.Replace("line-a", "line-b") + Tender + End));
            reused.IdentityReview.ShouldBe(1);
        }

        [Test]
        public void RejectsWrongDispatchHashOrChangedScopeAndDetectsIdenticalBytes()
        {
            Should.Throw<InvalidDataException>(() => SquarePosCorrectionEvidence.Compare(new string('F', 64), Prior, Prior));
            var otherDate = Bytes((Header + Start + Sale + Tender + End).Replace("2026-04-18", "2026-04-19"));
            Should.Throw<InvalidDataException>(() => SquarePosCorrectionEvidence.Compare(RecordedHash, Prior, otherDate));
            var same = SquarePosCorrectionEvidence.Compare(RecordedHash, Prior, Prior);
            same.CandidateSha256.ShouldBe(RecordedHash);
            same.Unchanged.ShouldBe(4);
            same.Sample.ShouldBeEmpty();
        }

        private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    }
}
