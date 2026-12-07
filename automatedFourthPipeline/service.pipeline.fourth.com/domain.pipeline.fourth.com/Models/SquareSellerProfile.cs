using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Models;

[PrimaryKey(nameof(BrandId), nameof(Environment), nameof(MerchantId))]
public sealed class SquareSellerProfile
{
    public int BrandId { get; set; }
    [MaxLength(16)] public string Environment { get; set; }
    [MaxLength(64)] public string MerchantId { get; set; }
    [MaxLength(512)] public string BusinessName { get; set; }
    public DateTime VerifiedUtc { get; set; }
}
