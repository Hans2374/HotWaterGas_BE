#nullable disable

namespace Repos.Models;

public class ProductPublishers
{
    public Guid ProductId { get; set; }
    public Guid PublisherId { get; set; }

    public virtual Products Product { get; set; }
    public virtual Publishers Publisher { get; set; }
}
