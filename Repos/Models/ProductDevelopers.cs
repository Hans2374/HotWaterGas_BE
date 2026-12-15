#nullable disable

namespace Repos.Models;

public class ProductDevelopers
{
    public Guid ProductId { get; set; }
    public Guid DeveloperId { get; set; }

    public virtual Products Product { get; set; }
    public virtual Developers Developer { get; set; }
}
