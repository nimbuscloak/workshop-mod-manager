namespace WorkshopModManager;

// 一份 Mod 快照与记录键绑定。源包换了路径或被替换后，已安装的版本仍可追溯到这份快照。
public sealed record ModRevision(string Key, string Snapshot, ModPackage Package, string? Fingerprint = null,
    DateTime? SourceModified = null);
public sealed record TagConflict(string Tag, string[] Mods);

public static class ModCatalog
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static ModPackage? Info(ProjectState state, string key) =>
        state.PackageInfo.GetValueOrDefault(key);

    public static string Source(ProjectState state, string key) => Info(state, key)?.File ?? key;

    public static string Label(ProjectState state, string key)
    {
        var package = Info(state, key);
        return DisplayName(package, package?.File ?? key);
    }

    internal static string DisplayName(ModPackage? package, string source) =>
        string.IsNullOrWhiteSpace(package?.Name) ? Path.GetFileName(package?.OriginalFile ?? source) : package.Name;

    public static string[] Tags(ProjectState state, string key) =>
        state.ModTags.GetValueOrDefault(key) ?? [];

    public static bool Warns(ProjectState state, string tag) =>
        state.TagWarnings.GetValueOrDefault(tag);

    internal static (string[] All, string[] Visible) ChangeSelection(IEnumerable<string> previous,
        IEnumerable<string> visible, bool invert)
    {
        var selected = previous.ToHashSet(Names);
        var scope = visible.Distinct(Names).ToArray();
        if (invert)
            selected.SymmetricExceptWith(scope);
        else
            selected.UnionWith(scope);
        return (selected.ToArray(), scope.Where(selected.Contains).ToArray());
    }

    // 从实际安装集合中加入或移除指定项，得到这次操作完成后应保留的 Mod。
    public static string[] Apply(ProjectState state, IEnumerable<string> selected, bool remove) =>
        (remove ? (state.Installed?.Mods ?? []).Except(selected, Names) :
            (state.Installed?.Mods ?? []).Union(selected, Names)).ToArray();

    public static string[] LegacyMods(ProjectState state, IEnumerable<string> desired, IEnumerable<string> updating) =>
        (state.Installed?.Mods ?? []).Intersect(desired, Names).Except(updating, Names)
            .Except((state.Installed?.Revisions ?? []).Select(revision => revision.Key), Names).ToArray();

    // 只提醒本次新增后才需要关注的同标签组合，已有组合照常保留。
    public static TagConflict[] Conflicts(ProjectState state, IEnumerable<string> selected)
    {
        var desired = Apply(state, selected, remove: false);
        var additions = desired.Except(state.Installed?.Mods ?? [], Names).ToHashSet(Names);
        var choices = TagCatalog.Choices(state);
        var parents = TagCatalog.Parents(choices);
        var names = choices.ToDictionary(tag => tag.Id, tag => tag.Label, Names);
        return desired.SelectMany(key => TagCatalog.IncludingParents(Tags(state, key), parents)
                .Where(tag => Warns(state, tag)).Select(tag => (Key: key, Tag: tag)))
            .GroupBy(entry => entry.Tag, Names)
            .Where(group => group.Skip(1).Any() && group.Any(entry => additions.Contains(entry.Key)))
            .Select(group => new TagConflict(names.GetValueOrDefault(group.Key, group.Key),
                group.Select(entry => Label(state, entry.Key)).ToArray())).ToArray();
    }
}
