using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace domain.pipeline.fourth.com.Services.Fourth.Timesheets
{
    public enum Fourth5dReceiptStatus
    {
        UnknownResponse,
        OrganisationMismatch,
        CountMismatch,
        UnexpectedDeletionCount,
        NoneReportedProcessed,
        PartialReportedProcessed,
        AllReportedProcessed
    }

    public sealed record Fourth5dReceiptEvidence(Fourth5dReceiptStatus Status, int? Submitted = null,
        int? Processed = null, int? Deleted = null, int? ErrorElements = null);

    /// <summary>
    /// Interprets the public 5d FAQ aggregate Result shape only. Not a delivery
    /// adapter or acceptance contract; no result authorizes a resend.
    /// </summary>
    public static class Fourth5dReceiptReader
    {
        private const int MaxResponseBytes = 256 * 1024;

        public static Fourth5dReceiptEvidence Read(int httpStatus, byte[] body, Guid expectedOrganisation, int expectedCount)
        {
            if (expectedOrganisation == Guid.Empty || expectedCount <= 0)
                throw new ArgumentException("Specify the expected Fourth organisation and number of submitted records.");
            if (httpStatus is < 200 or >= 300 || body == null || body.Length is 0 or > MaxResponseBytes)
                return new(Fourth5dReceiptStatus.UnknownResponse);

            XElement result;
            try
            {
                using var stream = new MemoryStream(body, writable: false);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxResponseBytes
                });
                result = XDocument.Load(reader).Root;
            }
            catch (XmlException) { return new(Fourth5dReceiptStatus.UnknownResponse); }

            if (result == null || result.Name != "Result" ||
                result.Nodes().OfType<XText>().Any(x => !string.IsNullOrWhiteSpace(x.Value)) ||
                result.Elements().Any(x => x.HasElements || x.Name.Namespace != XNamespace.None ||
                    x.Name.LocalName is not ("OrganisationId" or "SubmittedRecords" or "ProcessedRecords" or "DeletedRecords" or "Error")) ||
                !Guid.TryParseExact(Single(result, "OrganisationId"), "D", out var organisation))
                return new(Fourth5dReceiptStatus.UnknownResponse);
            if (organisation != expectedOrganisation)
                return new(Fourth5dReceiptStatus.OrganisationMismatch);
            if (!Count(result, "SubmittedRecords", out var submitted) || !Count(result, "ProcessedRecords", out var processed) ||
                !Count(result, "DeletedRecords", out var deleted))
                return new(Fourth5dReceiptStatus.UnknownResponse);

            // Never retain error strings: the published example includes an employee ID.
            var errors = result.Elements("Error").Count();
            var status = submitted != expectedCount || processed > submitted ? Fourth5dReceiptStatus.CountMismatch :
                deleted != 0 ? Fourth5dReceiptStatus.UnexpectedDeletionCount :
                processed == 0 ? Fourth5dReceiptStatus.NoneReportedProcessed :
                processed < submitted ? Fourth5dReceiptStatus.PartialReportedProcessed :
                errors != 0 ? Fourth5dReceiptStatus.UnknownResponse : Fourth5dReceiptStatus.AllReportedProcessed;
            return new(status, submitted, processed, deleted, errors);
        }

        private static string Single(XElement result, string key)
        {
            var values = result.Elements(key).Take(2).ToArray();
            return values.Length == 1 && !values[0].HasAttributes ? values[0].Value.Trim() : null;
        }

        private static bool Count(XElement result, string key, out int count) =>
            int.TryParse(Single(result, key), NumberStyles.None, CultureInfo.InvariantCulture, out count);
    }
}
