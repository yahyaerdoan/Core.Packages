using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace Core.PersistenceLayer.Pagings.Paging;

public class Paginate<T>
{
    public Paginate()
    {
        Items = [];
    }

    [Required]
    [Description("Items per page.")]
    public int Size { get; set; }

    [Required]
    [Description("Zero-based number of this page.")]
    public int Index { get; set; }

    [Required]
    [Description("Items across all pages.")]
    public int Count { get; set; }

    [Required]
    [Description("Number of pages.")]
    public int Pages { get; set; }

    [Required]
    [Description("This page's items.")]
    public IList<T> Items { get; set; }

    [Description("Whether a page comes before this one.")]
    public bool HasPrevious => Index > 0;

    [Description("Whether a page comes after this one.")]
    public bool HasNext => Index + 1 < Pages;

    /// <summary>This page with each item converted by <paramref name="selector"/>; the paging numbers stay the same.</summary>
    public Paginate<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return WithItems<TResult>([.. Items.Select(selector)]);
    }

    /// <summary>This page's paging numbers around <paramref name="items"/>, for items converted elsewhere (for example in one batched lookup).</summary>
    public Paginate<TResult> WithItems<TResult>(IList<TResult> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return new Paginate<TResult> { Items = items, Index = Index, Size = Size, Count = Count, Pages = Pages };
    }
}
