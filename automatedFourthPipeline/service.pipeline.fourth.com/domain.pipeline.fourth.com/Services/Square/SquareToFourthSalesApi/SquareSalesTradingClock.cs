using System;
using System.Globalization;
using com.fourth.pipeline.pos.Model;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed class SquareSalesTradingClock
    {
        public static readonly TimeOnly DefaultCutover = new TimeOnly(4, 0);
        public TimeZoneInfo Zone { get; }
        public TimeOnly Cutover { get; }

        public SquareSalesTradingClock(string timezone, TimeOnly? cutover = null)
        {
            if (string.IsNullOrWhiteSpace(timezone))
                throw new InvalidOperationException("Square location is missing its time zone.");
            Zone = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            Cutover = cutover ?? DefaultCutover;
        }

        public DateOnly TradingDate(DateTimeOffset instant)
        {
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Zone).DateTime);
            return instant.UtcDateTime < BoundaryUtc(date) ? date.AddDays(-1) : date;
        }

        public (DateTime StartUtc, DateTime EndUtc) Window(DateOnly date) =>
            (BoundaryUtc(date), BoundaryUtc(date.AddDays(1)));

        public (DateTime StartUtc, DateTime EndUtc) LastClosedWindow(DateTimeOffset now) =>
            Window(TradingDate(now).AddDays(-1));

        public static SquareSalesTradingClock ForSales(string timezone, string storeCutover, string defaultCutover)
        {
            var configured = storeCutover ?? defaultCutover;
            if (configured == null)
                return new SquareSalesTradingClock(timezone);
            if (!TimeOnly.TryParseExact(configured, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var cutover))
                throw new InvalidOperationException("The sales trading-day cutover must use local HH:mm (00:00–23:59).");
            return new SquareSalesTradingClock(timezone, cutover);
        }

        // Midnight partitions Square attendance reads, not the Fourth payroll work date.
        public static SquareSalesTradingClock ForAttendanceSource(string timezone) =>
            new SquareSalesTradingClock(timezone, TimeOnly.MinValue);

        public void Stamp(TransactionDatasetRow row, DateTimeOffset tradingInstant, DateTimeOffset eventInstant)
        {
            row.TradingDate = TradingDate(tradingInstant).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            row.Time = TimeZoneInfo.ConvertTime(eventInstant, Zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        public static DateTimeOffset ParseInstant(string value) =>
            DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

        private DateTime BoundaryUtc(DateOnly date)
        {
            var local = date.ToDateTime(Cutover, DateTimeKind.Unspecified);
            // Move a skipped wall-clock boundary forward. For a repeated
            // boundary use its first occurrence so adjacent days never overlap.
            while (Zone.IsInvalidTime(local))
                local = local.AddMinutes(1);
            if (Zone.IsAmbiguousTime(local))
            {
                var offsets = Zone.GetAmbiguousTimeOffsets(local);
                return new DateTimeOffset(local, offsets[0] > offsets[1] ? offsets[0] : offsets[1]).UtcDateTime;
            }
            return TimeZoneInfo.ConvertTimeToUtc(local, Zone);
        }
    }
}
