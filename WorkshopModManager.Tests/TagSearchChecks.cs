using System.Text.Json;
using WorkshopModManager;

// 用独立的项目记录验证旧标签的迁移、父级提醒、删除范围和搜索规则。
internal static class TagSearchChecks
{
    public static void Run()
    {
        var state = new ProjectState();
        Require(TagCatalog.Choices(state).Select(tag => tag.Name).SequenceEqual(["人物", "武器", "其他"]));
        state.ModTags["first.vpkmod"] = ["旧标签"];
        state.TagWarnings["旧标签"] = true;
        Require(TagCatalog.Choices(state).Any(tag => tag.Id == "旧标签" && tag.Parent == null));

        var child = TagCatalog.Save(state, null, "步枪", "武器");
        var otherChild = TagCatalog.Save(state, null, "步枪", "其他");
        Require(child != otherChild);
        RequireInvalid(() => TagCatalog.Save(state, null, "步枪", "武器"));
        var nested = TagCatalog.Save(state, null, "外观", child);
        RequireInvalid(() => TagCatalog.Save(state, "武器", "武器", nested));
        TagCatalog.Save(state, child, "狙击枪", "武器");
        TagCatalog.Save(state, "旧标签", "旧标签", "人物");

        state.ModTags["first.vpkmod"] = ["旧标签", child, "武器"];
        state.ModTags["second.vpkmod"] = [child];
        state.TagWarnings["武器"] = true;
        var stable = JsonSerializer.Deserialize<ProjectState>(JsonSerializer.Serialize(state))!;
        Require(TagCatalog.Choices(stable).Single(tag => tag.Id == child).Label == "武器 / 狙击枪");
        Require(ModCatalog.Conflicts(stable, ["first.vpkmod", "second.vpkmod"]).Single().Mods.Length == 2);
        Require(TagCatalog.MigrationPlan(stable).Select(tag => tag.ModCount).Sum() == 3);
        TagCatalog.Migrate(stable);
        Require(TagCatalog.MigrationPlan(stable).Length == 0);
        Require(ModCatalog.Conflicts(stable, ["first.vpkmod", "second.vpkmod"]).Single().Mods.Length == 2);
        RequireInvalid(() => TagCatalog.Assign(stable, ["first.vpkmod"], [child], replace: false));
        TagCatalog.Assign(stable, ["first.vpkmod", "second.vpkmod"], [nested], replace: false);
        var newLeaf = TagCatalog.Save(stable, null, "沙漠", nested, TagPlacement.AssignToChild);
        Require(ModCatalog.Tags(stable, "first.vpkmod").Contains(newLeaf));
        Require(TagCatalog.Choices(stable).Single(tag => tag.Id == newLeaf).Label == "武器 / 狙击枪 / 外观 / 沙漠");
        TagCatalog.Delete(stable, "武器");
        Require(ModCatalog.Tags(stable, "first.vpkmod").SequenceEqual(["旧标签"]));
        Require(ModCatalog.Tags(stable, "second.vpkmod").Length == 0);
        Require(TagCatalog.Choices(stable).Any(tag => tag.Id == otherChild));
        Require(!ModCatalog.Warns(stable, "武器"));

        Require(new ModSearch("FiXtUrE", false).Matches("Sample Mod", "FixtureAuthor", "mod.vpkmod", "武器"));
        Require(new ModSearch(@"\.vpkmod$", true).Matches("Sample Mod", "作者", "MOD.VPKMOD", "武器"));
        Require(new ModSearch("武器.*狙击", true).Matches("Sample Mod", null, "mod.vpkmod", "武器 / 狙击枪"));
        Require(!new ModSearch("^Unrelated", true).Matches("Sample Mod", "作者", "mod.vpkmod", "武器"));
        RequireInvalid(() => new ModSearch("[", true));
        CheckLabelTransitions();
        CheckReadIndex();
        Console.WriteLine("PASS · tag migration, multi-level tree, leaf-only assignment, conflict counts, deletion and literal/regex search.");
    }

    private static void CheckReadIndex()
    {
        var state = new ProjectState
        {
            Imported = ["mod-A", "MOD-a", "bare"],
            Installed = new("1", "index", [], ["mod-a", "installed-only"])
        };
        var first = TagCatalog.Save(state, null, "子类 A", "武器");
        var second = TagCatalog.Save(state, null, "子类 B", "武器");
        state.ModTags["mod-A"] = [first, second, first.ToUpperInvariant()];
        state.ModTags["installed-only"] = [second, "legacy-tag"];
        state.ModTags["unlisted"] = [first];
        var index = new ModTagIndex(state, TagCatalog.Choices(state));
        Require(index.Keys.SequenceEqual(["mod-A", "bare", "installed-only"]));
        Require(index.UntaggedCount == 1 && index.Count("武器") == 2);
        Require(index.Count(first) == 1 && index.Count(second) == 2);
        Require(index.Contains(first.ToUpperInvariant(), "MOD-A") && index.Contains("武器", "INSTALLED-ONLY"));
        Require(!index.Contains(first, "unlisted") && !index.Contains("人物", "bare"));
        Require(index.Label(first) == "武器 / 子类 A" && index.Label("legacy-tag") == "legacy-tag");
        Require(index.Contains("LEGACY-TAG", "installed-only"));
        state.ModTags.Remove("installed-only");
        var refreshed = new ModTagIndex(state, TagCatalog.Choices(state));
        Require(refreshed.UntaggedCount == 2 && refreshed.Count("武器") == 1);
    }

    private static void CheckLabelTransitions()
    {
        var state = new ProjectState();
        TagCatalog.Assign(state, ["first"], ["武器", "人物"], replace: true);
        RequireInvalid(() => TagCatalog.Save(state, null, "M4A1", "武器"));
        Require(TagCatalog.Choices(state).Single(tag => tag.Id == "武器").IsLeaf);
        var child = TagCatalog.Save(state, null, "M4A1", "武器", TagPlacement.KeepUnsorted);
        var unsorted = TagCatalog.Choices(state).Single(tag => tag.Label == "武器 / 未细分").Id;
        Require(ModCatalog.Tags(state, "first").Contains(unsorted));
        TagCatalog.Assign(state, ["first"], [child], replace: false, remove: unsorted);
        Require(ModCatalog.Tags(state, "first").ToHashSet().SetEquals(["人物", child]));
    }

    private static void RequireInvalid(Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new Exception("Invalid tag or search was accepted.");
    }

    private static void Require(bool expected)
    {
        if (!expected)
            throw new Exception("Tag or search test assertion failed.");
    }
}
