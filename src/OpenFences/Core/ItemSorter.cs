using System.Globalization;

namespace OpenFences.Core;

/// <summary>
/// 排列方式。Free（自由排列）：顺序完全由用户拖动决定，排序不做任何重排。
/// </summary>
public enum SortMode { Name = 0, Type = 1, Modified = 2, Free = 3 }

public readonly record struct ItemSortKey(string Name, bool IsDirectory, string Extension, DateTime ModifiedUtc);

public static class ItemSorter
{
    /// <summary>
    /// Name: natural (file2 before file10), culture-aware, ignoring case. Type: extension, then name.
    /// Modified: newest first, then name. Stable. Free: the given order, untouched.
    /// </summary>
    public static List<T> Sort<T>(IEnumerable<T> items, Func<T, ItemSortKey> key, SortMode mode, bool foldersFirst)
    {
        // 自由排列：保持传入顺序原样返回，不应用任何排序键。
        if (mode == SortMode.Free) return items.ToList();

        var text = Comparer<string>.Create(static (a, b) =>
            CultureInfo.CurrentCulture.CompareInfo.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering));

        var keyed = items.Select(item => (Item: item, Key: key(item))).ToList();
        var ordered = keyed.OrderBy(x => foldersFirst && !x.Key.IsDirectory);
        ordered = mode switch
        {
            // A dot in a folder name isn't a file type.
            SortMode.Type => ordered.ThenBy(x => x.Key.IsDirectory ? "" : x.Key.Extension, text),
            SortMode.Modified => ordered.ThenByDescending(x => x.Key.ModifiedUtc),
            _ => ordered,
        };
        return ordered.ThenBy(x => x.Key.Name, text).Select(x => x.Item).ToList();
    }
}