using System;
using System.ComponentModel.DataAnnotations;

namespace data.pipeline.fourth.com.Models
{
    public enum PosSalesReviewDecision
    {
        ImportConfirmed = 1,
        NotImportedConfirmed = 2,
        CorrectionRequired = 3
    }

    public class PosSalesReview
    {
        public int Id { get; set; }
        public int SubmissionId { get; set; }
        public PosSalesSubmission Submission { get; set; }
        public int Revision { get; set; }
        public PosSalesReviewDecision Decision { get; set; }
        [Required, StringLength(256)]
        public string ActorId { get; set; }
        [Required, StringLength(255)]
        public string FourthReference { get; set; }
        [Required, StringLength(1000)]
        public string ChangelogNote { get; set; }
        public DateTime RecordedAtUtc { get; set; }
    }
}
