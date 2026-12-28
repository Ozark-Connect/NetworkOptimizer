namespace NetworkOptimizer.Web.Services;

/// <summary>One picked value of a column: keep only matching rows, or with <see cref="Exclude"/>, drop them.</summary>
public interface IValueFilter<TField> where TField : struct, Enum
{
    TField Field { get; }
    string Value { get; }
    bool Exclude { get; }
}

/// <summary>
/// The edits a filter chip's editor makes to a page's filters, shared by Live Traffic and All Clients. A chip is one
/// field and kind (include or exclude); a value is in only one kind, so picking it in one drops it from the other.
/// </summary>
public static class ValueFilters<TField> where TField : struct, Enum
{
    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool InChip(IValueFilter<TField> f, TField field, bool exclude) =>
        f.Exclude == exclude && EqualityComparer<TField>.Default.Equals(f.Field, field);

    private static bool SameValue(IValueFilter<TField> f, TField field, string value) =>
        EqualityComparer<TField>.Default.Equals(f.Field, field) && Same(f.Value, value);

    /// <summary>The values a chip holds.</summary>
    public static IReadOnlySet<string> Selected<T>(IEnumerable<T> filters, TField field, bool exclude) where T : IValueFilter<TField> =>
        filters.Where(f => InChip(f, field, exclude)).Select(f => f.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The kind a column's own filter control opens: Exclude only when the column hides values and keeps none.</summary>
    public static bool OpensExcluding<T>(IReadOnlyCollection<T> filters, TField field) where T : IValueFilter<TField> =>
        filters.Any(f => InChip(f, field, true)) && !filters.Any(f => InChip(f, field, false));

    /// <summary>Adds the value to its chip, or takes it out when it is there.</summary>
    public static void Toggle<T>(List<T> filters, T filter) where T : IValueFilter<TField>
    {
        if (filters.RemoveAll(f => InChip(f, filter.Field, filter.Exclude) && Same(f.Value, filter.Value)) == 0) Add(filters, filter);
    }

    public static void Add<T>(List<T> filters, T filter) where T : IValueFilter<TField>
    {
        filters.RemoveAll(f => SameValue(f, filter.Field, filter.Value));
        filters.Add(filter);
    }

    /// <summary>Takes these values out of a chip; null takes the whole chip.</summary>
    public static void Clear<T>(List<T> filters, TField field, bool exclude, IReadOnlyList<string>? values = null) where T : IValueFilter<TField> =>
        filters.RemoveAll(f => InChip(f, field, exclude) && (values == null || values.Any(v => Same(f.Value, v))));

    /// <summary>Include / Exclude: a chip's values move to the other kind, joining any already there.</summary>
    public static void SwitchKind<T>(List<T> filters, TField field, bool exclude, Func<TField, string, bool, T> make) where T : IValueFilter<TField>
    {
        var moving = filters.Where(f => InChip(f, field, !exclude)).Select(f => f.Value).ToList();
        Clear(filters, field, !exclude);
        foreach (var value in moving.Where(v => !filters.Any(f => SameValue(f, field, v)))) filters.Add(make(field, value, exclude));
    }
}
