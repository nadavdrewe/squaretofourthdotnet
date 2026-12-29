using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace data.pipeline.fourth.com.Models;

public sealed class PosSalesSubmissionTotal
{
    [Key, ForeignKey(nameof(Submission)), DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int SubmissionId { get; set; }
    public PosSalesSubmission Submission { get; set; }
    public int BrandId { get; set; }
    public int StoreIntegrationId { get; set; }
    public int StoreId { get; set; }
    public DateOnly TradingDate { get; set; }
    public DateTime CapturedUtc { get; set; }
    [Required, StringLength(64)] public string PayloadSha256 { get; set; }
    [Required, StringLength(128)] public string SquareLocationId { get; set; }
    [Required, StringLength(255)] public string FourthSiteCode { get; set; }
    public int Checks { get; set; }
    public int Orders { get; set; }
    public int Payments { get; set; }
    public int Refunds { get; set; }
    [Column(TypeName="decimal(28,9)")] public decimal Items { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal ItemPaid { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal ItemTax { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal Discounts { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal VoidTax { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal Tips { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal Charges { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal Collected { get; set; }
    [Column(TypeName="decimal(19,2)")] public decimal Returned { get; set; }
    [Required] public string PaymentMethodsJson { get; set; }
}
