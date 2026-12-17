namespace WorkshopModManager;

// 标签在字典里用固定 ID 保存。Name 可编辑，Parent 保存上级标签的 ID。
public sealed record ProjectTag(string Name, string? Parent = null);
internal sealed record TagChoice(string Id, string Name, string? Parent, string Label, bool IsLeaf);
internal sealed record TagMigration(string Tag, string Label, int ModCount);
internal enum TagPlacement { KeepUnsorted, AssignToChild }
internal sealed class TagPlacementRequiredException(string label, int count, bool canAssignToChild) : ArgumentException
{
    public string Label { get; } = label;
    public int Count { get; } = count;
    public bool CanAssignToChild { get; } = canAssignToChild;
}

internal static class TagCatalog
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] Presets = ["人物", "武器", "其他"];

    // 旧项目只在 Mod 和提醒上保存了标签名。首次编辑标签前，把旧名称按原 ID 带入默认分类。
    private static Dictionary<string, ProjectTag> Definitions(ProjectState state)
    {
        if (state.TagDefinitions != null)
            return new(state.TagDefinitions, Names);
        var tags = Presets.ToDictionary(name => name, name => new ProjectTag(name), Names);
        foreach (var name in state.ModTags.Values.SelectMany(tags => tags).Concat(state.TagWarnings.Keys))
            tags.TryAdd(name, new(name));
        return tags;
    }

    public static TagChoice[] Choices(ProjectState state)
    {
        var tags = Definitions(state);
        var children = tags.Where(pair => pair.Value.Parent != null).ToLookup(pair => pair.Value.Parent!, Names);
        var all=new List<TagChoice>(tags.Count);
        var seen=new HashSet<string>(Names);
        var stack=new Stack<(KeyValuePair<string,ProjectTag> Entry,string Prefix)>();
        foreach(var root in tags.Where(pair=>pair.Value.Parent==null).Reverse())stack.Push((root,""));
        while(stack.TryPop(out var item))
        {
            var (entry,prefix)=item;
            if(!seen.Add(entry.Key))continue;
            var label=prefix.Length==0?entry.Value.Name:$"{prefix} / {entry.Value.Name}";
            all.Add(new(entry.Key,entry.Value.Name,entry.Value.Parent,label,!children.Contains(entry.Key)));
            foreach(var child in children[entry.Key].OrderByDescending(pair=>pair.Value.Name,Names))stack.Push((child,label));
        }
        return all.ToArray();
    }

    // 标签可以继续向下细分。父级发生变化时，先阻止环，再检查受影响的直接归属。
    public static string Save(ProjectState state, string? id, string name, string? parent, TagPlacement? placement = null)
    {
        var tags = Definitions(state);
        name = name.Trim();
        if (name.Length is 0 or > 40 || name.Any(char.IsControl) || name.Contains('/'))
            throw new ArgumentException("标签名需要 1 到 40 个字符，且不能包含斜杠。");
        if (id != null && !tags.ContainsKey(id))
            throw new ArgumentException("此标签已不存在。");
        if (parent != null && (!tags.ContainsKey(parent) || id != null &&
            IncludingParents([parent], ParentLinks(tags)).Contains(id, Names)))
            throw new ArgumentException("请为标签选择分支之外的上级。");
        if (tags.Any(pair => !Names.Equals(pair.Key, id) && Names.Equals(pair.Value.Parent, parent) && Names.Equals(pair.Value.Name, name)))
            throw new ArgumentException("同一层级已有这个名称。");
        if (parent != null && (id == null || !Names.Equals(tags[id].Parent, parent)))
        {
            var count = state.ModTags.Values.Count(assigned => assigned.Contains(parent, Names));
            if (count > 0)
            {
                var canAssignToChild = id == null || !tags.Values.Any(tag => Names.Equals(tag.Parent, id));
                if (placement == null || placement == TagPlacement.AssignToChild && !canAssignToChild)
                    throw new TagPlacementRequiredException(tags[parent].Name, count, canAssignToChild);
                id ??= Guid.NewGuid().ToString("N");
                tags[id] = new(name, parent);
                var destination = placement == TagPlacement.KeepUnsorted ? UnsortedLeaf(tags, parent) : id;
                MoveAssignments(state, parent, destination);
            }
        }
        id ??= Guid.NewGuid().ToString("N");
        tags[id] = new(name, parent);
        state.TagDefinitions = tags;
        return id;
    }

    public static TagMigration[] MigrationPlan(ProjectState state, IEnumerable<TagChoice>? choices = null)
    {
        var counts = state.ModTags.Values.SelectMany(direct => direct.Distinct(Names))
            .CountBy(tag => tag, Names).ToDictionary(pair => pair.Key, pair => pair.Value, Names);
        return (choices ?? Choices(state)).Where(tag => !tag.IsLeaf && counts.ContainsKey(tag.Id))
            .Select(tag => new TagMigration(tag.Id, tag.Label, counts[tag.Id])).ToArray();
    }

    // 旧版允许 Mod 直接挂在父级。用户确认后，把直接归属移入该分类的「未细分」叶节点。
    public static void Migrate(ProjectState state)
    {
        var tags = Definitions(state);
        foreach (var entry in MigrationPlan(state))
            MoveAssignments(state, entry.Tag, UnsortedLeaf(tags, entry.Tag));
        state.TagDefinitions = tags;
    }

    private static string UnsortedLeaf(Dictionary<string, ProjectTag> tags, string parent)
    {
        for (var index = 1; ; index++)
        {
            var name = index == 1 ? "未细分" : $"未细分 {index}";
            var existing = tags.FirstOrDefault(pair => Names.Equals(pair.Value.Parent, parent) && Names.Equals(pair.Value.Name, name));
            if (existing.Key == null)
            {
                var id = Guid.NewGuid().ToString("N");
                tags.Add(id, new(name, parent));
                return id;
            }
            if (!tags.Values.Any(tag => Names.Equals(tag.Parent, existing.Key)))
                return existing.Key;
        }
    }

    private static void MoveAssignments(ProjectState state, string from, string to)
    {
        foreach (var (mod, tags) in state.ModTags.ToArray())
            if (tags.Contains(from, Names))
                state.ModTags[mod] = tags.Select(tag => Names.Equals(tag, from) ? to : tag).Distinct(Names).ToArray();
    }

    // 移除整条分支及关联的分类与提醒记录。Mod 登记和安装记录仍由各自的操作维护。
    public static void Delete(ProjectState state, string id)
    {
        var tags = Definitions(state);
        var removed = Branch(Choices(state), id);
        foreach (var tag in removed)
        {
            tags.Remove(tag);
            state.TagWarnings.Remove(tag);
        }
        foreach (var mod in state.ModTags.Keys.ToArray())
            state.ModTags[mod] = state.ModTags[mod].Where(tag => !removed.Contains(tag)).ToArray();
        state.TagDefinitions = tags;
    }

    public static HashSet<string> Branch(IEnumerable<TagChoice> tags, string id)
    {
        var all=tags.ToArray();
        var descendants=all.Where(tag=>tag.Parent!=null).ToLookup(tag=>tag.Parent!,Names);
        var branch=new HashSet<string>(Names);
        if(!all.Any(tag=>Names.Equals(tag.Id,id)))return branch;
        var pending=new Stack<string>();pending.Push(id);
        while(pending.TryPop(out var item))
            if(branch.Add(item))foreach(var child in descendants[item])pending.Push(child.Id);
        return branch;
    }

    public static void Assign(ProjectState state, IEnumerable<string> mods, string[] tags, bool replace, string? remove = null)
    {
        var leaves = Choices(state).Where(tag => tag.IsLeaf).Select(tag => tag.Id).ToHashSet(Names);
        if (tags.Any(tag => !leaves.Contains(tag)))
            throw new ArgumentException("只能把 Mod 归入末级标签。");
        var changes = mods.Distinct(Names).Select(mod =>
        {
            var previous = replace ? [] : ModCatalog.Tags(state, mod);
            var assigned = previous.Where(tag => !Names.Equals(tag, remove)).Union(tags, Names).ToArray();
            return (mod, assigned);
        }).ToArray();
        if (changes.Any(change => change.assigned.Any(tag => !leaves.Contains(tag))))
            throw new ArgumentException("请先迁移旧分类，再给这些 Mod 分配标签。");
        if (changes.Any(change => change.assigned.Length > 20))
            throw new ArgumentException("每个 Mod 最多分配 20 个标签。");
        foreach (var (mod, assigned) in changes)
        {
            if (assigned.Length == 0)
                state.ModTags.Remove(mod);
            else
                state.ModTags[mod] = assigned;
        }
    }

    // 父级筛选和提醒都复用这份展开结果，去重后每个 Mod 对同一标签只计一次。
    public static string[] IncludingParents(IEnumerable<string> direct, IReadOnlyDictionary<string, string> parents)
    {
        var result = new HashSet<string>(Names);
        foreach (var tag in direct)
        {
            var current = tag;
            while (result.Add(current) && parents.TryGetValue(current, out var parent))
                current = parent;
        }
        return result.ToArray();
    }

    public static Dictionary<string, string> Parents(IEnumerable<TagChoice> tags) =>
        tags.Where(tag => tag.Parent != null).ToDictionary(tag => tag.Id, tag => tag.Parent!, Names);

    private static Dictionary<string, string> ParentLinks(Dictionary<string, ProjectTag> tags) =>
        tags.Where(pair => pair.Value.Parent != null).ToDictionary(pair => pair.Key, pair => pair.Value.Parent!, Names);
}
