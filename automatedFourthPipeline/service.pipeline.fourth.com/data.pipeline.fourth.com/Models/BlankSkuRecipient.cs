namespace data.pipeline.fourth.com.Models;

public sealed class BlankSkuRecipient
{
    public int Id { get; set; }
    public int BrandId { get; set; }
    public Brand Brand { get; set; }
    public string Email { get; set; }
    public bool Enabled { get; set; }
}
