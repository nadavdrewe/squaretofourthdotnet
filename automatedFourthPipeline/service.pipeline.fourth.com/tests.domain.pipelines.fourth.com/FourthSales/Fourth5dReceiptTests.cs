using System;
using System.Text;
using System.Text.Json;
using domain.pipeline.fourth.com.Services.Fourth.Timesheets;
using NUnit.Framework;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class Fourth5dReceiptTests
    {
        private static readonly Guid Organisation = Guid.Parse("9642b33c-73c6-4478-a21d-aa2a8b443ad6");

        [TestCase(3, 4, 0, "<Error>Unmapped test employee [test-staff-id]</Error>", Fourth5dReceiptStatus.PartialReportedProcessed)]
        [TestCase(4, 4, 0, "", Fourth5dReceiptStatus.AllReportedProcessed)]
        [TestCase(0, 4, 0, "<Error>Unmapped test employee [test-staff-id]</Error>", Fourth5dReceiptStatus.NoneReportedProcessed)]
        [TestCase(4, 5, 0, "", Fourth5dReceiptStatus.CountMismatch)]
        [TestCase(5, 4, 0, "", Fourth5dReceiptStatus.CountMismatch)]
        [TestCase(3, 4, 1, "", Fourth5dReceiptStatus.UnexpectedDeletionCount)]
        [TestCase(4, 4, 0, "<Error>Unexpected error</Error>", Fourth5dReceiptStatus.UnknownResponse)]
        public void ClassifiesOnlyBatchEvidence(int processed, int submitted, int deleted, string optionalError, Fourth5dReceiptStatus status)
        {
            var evidence = Fourth5dReceiptReader.Read(200, Make(processed, submitted, deleted, optionalError), Organisation, 4);
            evidence.Status.ShouldBe(status);
            evidence.Submitted.ShouldBe(submitted);
            evidence.Processed.ShouldBe(processed);
            evidence.Deleted.ShouldBe(deleted);
            JsonSerializer.Serialize(evidence).ShouldNotContain("test-staff-id");
        }

        [Test]
        public void RefusesUnprovenScopeAndMalformedOrExpandedXml()
        {
            Fourth5dReceiptReader.Read(503, Make(4, 4, 0), Organisation, 4).Status.ShouldBe(Fourth5dReceiptStatus.UnknownResponse);
            Fourth5dReceiptReader.Read(200, Make(4, 4, 0), Guid.NewGuid(), 4).Status.ShouldBe(Fourth5dReceiptStatus.OrganisationMismatch);
            foreach (var payload in new[] {
                "<Result><OrganisationId>invalid</OrganisationId></Result>",
                "<!DOCTYPE Result [<!ENTITY a 'data'>]><Result>&a;</Result>",
                Encoding.UTF8.GetString(Make(4, 4, 0)).Replace("</Result>", "<SubmittedRecords>4</SubmittedRecords></Result>"),
                Encoding.UTF8.GetString(Make(4, 4, 0)).Replace("<DeletedRecords>0</DeletedRecords>", ""),
                Encoding.UTF8.GetString(Make(4, 4, 0)).Replace("<Result>", "<Result xmlns=\"urn:unknown\">"),
            })
                Fourth5dReceiptReader.Read(200, Encoding.UTF8.GetBytes(payload), Organisation, 4).Status
                    .ShouldBe(Fourth5dReceiptStatus.UnknownResponse);
        }

        private static byte[] Make(int processed, int submitted, int deleted, string optionalError = "") =>
            Encoding.UTF8.GetBytes($"<Result><OrganisationId>{Organisation:D}</OrganisationId>" +
                $"<ProcessedRecords>{processed}</ProcessedRecords><SubmittedRecords>{submitted}</SubmittedRecords>" +
                $"{optionalError}<DeletedRecords>{deleted}</DeletedRecords></Result>");
    }
}
