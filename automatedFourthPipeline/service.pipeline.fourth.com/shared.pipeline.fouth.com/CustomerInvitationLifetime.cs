using System;

namespace shared.pipeline.fourth.com
{
    public static class CustomerInvitationLifetime
    {
        public const int MinimumHours = 48;
        public static DateTime EarliestExpiry(DateTime issuedAtUtc) => issuedAtUtc.AddHours(MinimumHours);
    }
}
