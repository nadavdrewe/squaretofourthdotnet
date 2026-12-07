using System;
using System.ComponentModel.DataAnnotations;
using data.pipeline.fourth.com.Interfaces.Public;

namespace data.pipeline.fourth.com.Models.Configs.Store
{
    public class FourthWorkforceStoreConfig : IAmActive, IAmTimestampable
    {
        public int Id { get; set; }
        public int StoreIntegrationId { get; set; }
        public StoreIntegration StoreIntegration { get; set; }

        [StringLength(255)]
        [Display(Name = "Fourth workforce / T&A location code")]
        public string LocationCode { get; set; }

        [Display(Name = "Use this confirmed workforce location mapping")]
        public bool Active { get; set; }
        public DateTime WhenCreatedUTC { get; set; }
        public DateTime WhenUpdatedUTC { get; set; }
    }
}
