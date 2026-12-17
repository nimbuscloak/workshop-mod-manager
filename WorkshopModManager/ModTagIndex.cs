namespace WorkshopModManager;

// 一个页面刷新周期的查询模型。树的计数与列表的分类筛选共享同一份祖先展开结果。
internal sealed class ModTagIndex
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, string> labels;
    private readonly Dictionary<string, HashSet<string>> members = new(Names);

    public IReadOnlyList<string> Keys { get; }
    public int UntaggedCount { get; }

    public ModTagIndex(ProjectState state, TagChoice[] choices)
    {
        Keys = state.Imported.Union(state.Installed?.Mods ?? [], Names).ToArray();
        labels = choices.ToDictionary(tag => tag.Id, tag => tag.Label, Names);
        var parents = TagCatalog.Parents(choices);
        foreach (var key in Keys)
        {
            var direct = ModCatalog.Tags(state, key);
            if (direct.Length == 0)
            {
                UntaggedCount++;
                continue;
            }
            foreach (var tag in TagCatalog.IncludingParents(direct, parents))
            {
                if (!members.TryGetValue(tag, out var group))
                    members[tag] = group = new(Names);
                group.Add(key);
            }
        }
    }

    public string Label(string id) => labels.GetValueOrDefault(id, id);
    public int Count(string id) => members.TryGetValue(id, out var group) ? group.Count : 0;
    public bool Contains(string id, string key) => members.TryGetValue(id, out var group) && group.Contains(key);
}
