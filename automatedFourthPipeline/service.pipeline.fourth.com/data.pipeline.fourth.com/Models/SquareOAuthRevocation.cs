using System;

namespace data.pipeline.fourth.com.Models
{
    public sealed class SquareOAuthRevocation
    {
        public int OAuthApplicationId { get; set; }
        public string Environment { get; set; }
        public string MerchantKey { get; set; }
        public DateTime RevokedAtUtc { get; set; }
    }
}
