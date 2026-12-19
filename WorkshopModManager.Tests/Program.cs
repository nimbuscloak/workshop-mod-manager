using System.IO.Hashing;
using Encoding = System.Text.Encoding;
using K4os.Compression.LZ4.Streams;
using ValveKeyValue;
using ValveKeyValue.KeyValues3;
using ValveResourceFormat;
using ValveResourceFormat.ResourceTypes;
using WorkshopModManager;

// Test-only helper: owned subprocess never receives a live Workshop path.
if (args is [var ownedMode,var testFolder] && (ownedMode=="--hold-fixture-lock" || ownedMode=="--crash-fixture-stage"))
{
    var dir=new DirectoryInfo(Path.GetFullPath(testFolder));
    if(!dir.Name.StartsWith("owned-handle-fixture-",StringComparison.Ordinal) ||
        !File.Exists(Path.Combine(dir.FullName,"fixture-marker"))) throw new ArgumentException("Not a generated handle test.");
    if(ownedMode=="--hold-fixture-lock")
    {
        using var file=new FileStream(Path.Combine(dir.FullName,"dummy.vpk"),FileMode.Open,FileAccess.Read,FileShare.None);
        File.WriteAllText(Path.Combine(dir.FullName,"lock-acquired"),"ready");
        Console.ReadLine();
    }
    else
    {
        var fixtureLibrary=new SteamLibrary(Path.Combine(dir.FullName,"steam"));
        WorkshopRepair.Prepare(Path.Combine(dir.FullName,"records"),fixtureLibrary.Resolve(654),DateTime.Now,0,
            game:new Cs2WriteGuard(()=>false),moved:n=>
            {
                if(n!=1) return;
                File.WriteAllText(Path.Combine(dir.FullName,"first-move"),"ready");
                Console.ReadLine(); // parent kills this owned process at the durable cut
            });
    }
    return;
}

if (args is ["--baseline-loop-tests", var fixtureRoot])
{
    var isolated=Directory.CreateDirectory(Path.Combine(fixtureRoot,Guid.NewGuid().ToString("N"))).FullName;
    await BaselineLoopChecks.Run(isolated,CreateOriginal);
    await CommandCancellationChecks.Run(isolated,CreateOriginal);
    BaselineRecoveryChecks.Run(isolated);
    await BaselineInstallResetChecks.Run(isolated,CreateOriginal);
    return;
}

if (args is ["--formal-smoke", var releaseRoot])
{
    await FormalReleaseSmoke.Run(releaseRoot, CreateOriginal, CreateMod);
    return;
}

if (args is ["--storage-switch-smoke", var storageRoot])
{
    StorageStartupSmoke.Run(storageRoot);
    return;
}

if (args is ["--preview", var dst, var temp])
{
    var fx=Directory.CreateDirectory(Path.Combine(temp,Guid.NewGuid().ToString("N"))).FullName;
    var sid=SteamLibrary.Zed;
    var sr=Directory.CreateDirectory(Path.Combine(fx,"steam")).FullName;
    var apps=Directory.CreateDirectory(Path.Combine(sr,"steamapps")).FullName;
    var wr=Directory.CreateDirectory(Path.Combine(apps,"workshop")).FullName;
    var dr=Path.Combine(fx,"records");
    Directory.CreateDirectory(Path.Combine(wr,"content","730",sid.ToString()));
    File.WriteAllText(Path.Combine(apps,"libraryfolders.vdf"),"\"libraryfolders\" { \"0\" { \"path\" \""+sr.Replace("\\","\\\\")+"\" } }");
    File.WriteAllText(Path.Combine(wr,"appworkshop_730.acf"),"\"AppWorkshop\" { \"WorkshopItemsInstalled\" { \""+sid+"\" { \"manifest\" \"104\" } } }");
    var lib=new SteamLibrary(sr); var wi=lib.Resolve(sid); var mgr=new Installer(dr,lib.Resolve,Console.WriteLine);
    CreateOriginal(wi); mgr.Establish(wi);
    var names=new[]{"训练场光照.vpkmod","材质示例.vpkmod","界面资源.vpkmod","地图地表.vpkmod","音频样例.vpkmod","道具模型.vpkmod","场景纹理.vpkmod"};
    var inputs=names.Select((n,i)=>CreateMod(fx,sid,n,("demo/"+i+".txt",Encoding.UTF8.GetBytes(n)))).ToArray();
    mgr.Import(wi,inputs); var ps=mgr.Read(sid);
    var damaged=ModCatalog.Source(ps,inputs[1]);var data=File.ReadAllBytes(damaged);data[^1]^=1;File.WriteAllBytes(damaged,data);
    File.Delete(ModCatalog.Source(ps,inputs[2]));
    Environment.SetEnvironmentVariable("WORKSHOP_MOD_DATA",dr); Environment.SetEnvironmentVariable("WORKSHOP_MOD_STEAM_ROOT",sr);
    UiPreview.Capture(dst,sid); return;
}

// The public test runner uses only generated fixtures in a fresh child of the supplied test directory.
if (args is not [var tempRoot]) throw new ArgumentException("Usage: pass a temporary directory for generated fixtures.");
var root = Directory.CreateDirectory(Path.Combine(tempRoot, Guid.NewGuid().ToString("N"))).FullName;

AuditChecks.Run(root,CreateOriginal,CreateMod);
await UpdateChecks.Run(root);
TagSearchChecks.Run();
WorkshopLinkChecks.Run();
ProtectionChecks.Run(root);
ExternalCheckFixture.Run(root,CreateOriginal,CreateMod);
WorkshopRepairChecks.Run(root);
BaselineRecoveryChecks.Run(root);
ModFileBaselineChecks.Run(root, CreateOriginal, CreateMod);
StorageTransferChecks.Run(root, CreateOriginal, CreateMod);

// 构造本地工坊清单，测试时可以通过改 manifest 模拟 Steam 更新，无需联网。
var steam = Directory.CreateDirectory(Path.Combine(root, "steam")).FullName;
var steamApps = Directory.CreateDirectory(Path.Combine(steam, "steamapps")).FullName;
var workshop = Directory.CreateDirectory(Path.Combine(steamApps, "workshop")).FullName;
File.WriteAllText(Path.Combine(steamApps, "libraryfolders.vdf"),
    "\"libraryfolders\" { \"0\" { \"path\" \"" + steam.Replace("\\", "\\\\") + "\" } }");
var manifest = Path.Combine(workshop, "appworkshop_730.acf");
void SetVersions(string first, string second) => File.WriteAllText(manifest, $$"""
    "AppWorkshop" { "WorkshopItemsInstalled" {
        "3191706064" { "manifest" "{{first}}" }
        "5555555" { "manifest" "{{second}}" }
    } }
    """);
SetVersions("111", "222");
foreach (var id in new ulong[] { 3191706064, 5555555 })
    Directory.CreateDirectory(Path.Combine(workshop, "content", "730", id.ToString()));
var library = new SteamLibrary(steam);
var a = library.Resolve(3191706064);
var b = library.Resolve(5555555);
Require(a.Version == "111" && b.Version == "222", "Steam manifests");
var installer = new Installer(Path.Combine(root, "state"), library.Resolve, Console.WriteLine);
var locations = new StorageSettings(Path.Combine(root, "custom baselines"), Path.Combine(root, "custom cache"));
installer.SetLocations(locations);
Require(new Installer(installer.Storage, library.Resolve, Console.WriteLine).Locations == locations, "custom folders persisted");
var aIndex = CreateOriginal(a);
var bIndex = CreateOriginal(b);
var originalA = File.ReadAllBytes(aIndex);
var originalB = File.ReadAllBytes(bIndex);
var repair = WorkshopRepair.Prepare(installer.Storage, a, DateTime.Now, 0);
foreach (var name in repair.Files)
    File.Copy(Path.Combine(Path.GetDirectoryName(a.Directory)!, repair.BackupName, name), Path.Combine(a.Directory, name));
installer.EstablishAfterSteamRepair(a);
Require(!WorkshopRepair.IsPending(installer.Storage, a.Id) && installer.Read(a.Id).ObservedVersion == a.Version &&
    File.ReadAllBytes(installer.Read(a.Id).Baseline!.Snapshot).AsSpan().SequenceEqual(originalA), "Steam repair creates baseline for the current version");
installer.Establish(a);
installer.Establish(b);
var cleanSnapshot = installer.Read(a.Id).Baseline!.Snapshot;
File.AppendAllText(aIndex, "simulated external edit");
var blockedExternalBaseline = false;
try { installer.Establish(a); }
catch (InvalidOperationException error) when (error.Message.Contains("原有基线已保留"))
{
    blockedExternalBaseline = true;
}
Require(blockedExternalBaseline && installer.Read(a.Id).Baseline!.Snapshot == cleanSnapshot &&
    File.ReadAllBytes(cleanSnapshot).AsSpan().SequenceEqual(originalA), "external edit cannot replace an existing baseline");
installer.EstablishExternallyVerified(a,installer.InspectBaseline(a));
Require(installer.Read(a.Id).Baseline!.Snapshot != cleanSnapshot, "explicit replacement commits new snapshot");
File.WriteAllBytes(aIndex, originalA);
installer.Establish(a, replaceExisting: true);
Require(Path.GetDirectoryName(installer.Read(a.Id).Baseline!.Snapshot) == installer.SnapshotFolder(a.Id), "custom baseline directory used");
Require(installer.DescribeBaseline(a.Id).Rows.Any(row => row.Kind == "原始资源" && row.Path == "original.txt"),
    "baseline file list");
var originalSnapshot = installer.Read(a.Id).Baseline!.Snapshot;
installer.SetLocations(locations with { Baselines = Path.Combine(root, "new baselines") });
installer.RelocateBaseline(a.Id);
Require(!File.Exists(originalSnapshot) && File.Exists(installer.Read(a.Id).Baseline!.Snapshot), "baseline relocated");
var abandoned = Directory.CreateDirectory(Path.Combine(a.Directory, ".workshop-mod-interrupted")).FullName;
File.WriteAllText(Path.Combine(abandoned, "partial.vpk"), "partial data");
var abandonedState = installer.Read(a.Id);
abandonedState.Staging.Add(new(a.Directory, abandoned));
installer.Save(a.Id, abandonedState);
installer.Refresh(a);
Require(!Directory.Exists(abandoned), "interrupted staging cleaned");
var firstMod = CreateMod(root, a.Id, "models.vpkmod", ("nested/other.patch", Encoding.UTF8.GetBytes("""
    <!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
    {
        patch_setting = { mode = "simple" target_path = "scripts/example.vdata_c" }
        block_patches = [ { index = 0 type = "DATA" operations = [ { op = "Set" path = "message" value = "new" } ] } ]
    }
    """)), ("mods/model.txt", "model"u8.ToArray()));
var secondMod = CreateMod(root, a.Id, "shaders.vpkmod", ("mods/shader.txt", "shader"u8.ToArray()));
var legacyCatalog = new Installer(Path.Combine(root, "legacy-catalog"), library.Resolve, Console.WriteLine);
var legacyState = new ProjectState { Imported = [secondMod] };
var legacyDir = Directory.CreateDirectory(Path.Combine(legacyCatalog.Storage, a.Id.ToString(), "packages")).FullName;
var existingLegacyMod = Path.Combine(legacyDir, ModVersions.Identify(secondMod) + ".vpkmod");
File.Copy(secondMod, existingLegacyMod);
legacyState.PackageInfo[secondMod] = ModPackage.Read(existingLegacyMod) with { OriginalFile = secondMod };
legacyCatalog.Save(a.Id, legacyState);
Require(legacyCatalog.HasModBaseline(a.Id, legacyState, secondMod) &&
    legacyCatalog.FindProjectModFile(a.Id, legacyState, secondMod) == existingLegacyMod, "previously managed package remains readable");
legacyCatalog.RebuildModBaseline(a.Id, secondMod, legacyCatalog.InspectModBaseline(a.Id, secondMod));
var legacyPromoted = ModCatalog.Source(legacyCatalog.Read(a.Id), secondMod);
Require(legacyPromoted != existingLegacyMod && File.Exists(existingLegacyMod) && File.Exists(secondMod) && File.Exists(legacyPromoted),
    "explicit promotion preserves old package and original");
var mismatchBlocked = false;
try { installer.Import(b, [firstMod]); }
catch (InvalidOperationException) { mismatchBlocked = true; }
Require(mismatchBlocked, "wrong project rejected");
installer.Import(a, [firstMod, secondMod]);
var tagged = installer.Read(a.Id);
tagged.ModTags[firstMod] = ["武器外观", "演示标签"];
tagged.ModTags[secondMod] = ["武器外观"];
Require(ModCatalog.Conflicts(tagged, [firstMod, secondMod]).Length == 0, "tag reminders are opt-in");
tagged.TagWarnings["武器外观"] = true;
installer.Save(a.Id, tagged);
Require(ModCatalog.Info(tagged, firstMod)?.Author == "Test", "package name and author read at import");
Require(ModCatalog.Conflicts(tagged, [firstMod]).Length == 0, "first mod with a tag does not warn");
Require(ModCatalog.Conflicts(tagged, [firstMod, secondMod]).Single().Mods.Length == 2, "batch tag conflict");
var originalBackup = ModCatalog.Source(installer.Read(a.Id), firstMod);
Require(originalBackup != firstMod && originalBackup.StartsWith(installer.ProjectModDirectory(a.Id) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
    File.ReadAllBytes(originalBackup).AsSpan().SequenceEqual(File.ReadAllBytes(firstMod)), "import saves independent project copy");
var contents = installer.DescribeMod(a, firstMod);
Require(installer.DescribeLocalMod(a.Id, firstMod).LocalFile == originalBackup, "local backup can be located without Steam");
Require(contents.Rows.Any(row => row.Kind == "新增" && row.Path == "mods/model.txt"), "mod compared against baseline");
Require(contents.Rows.Any(row => row.Kind == "补丁" && row.Info == "scripts/example.vdata_c"), "patch target visible");
Require(Directory.Exists(locations.Cache) &&
    !Directory.EnumerateFiles(locations.Cache, "*", SearchOption.AllDirectories).Any(), "view cache released");
installer.ChangeMods(a, [firstMod]);
var firstInstalled = installer.Read(a.Id);
Require(firstInstalled.Installed!.Mods.SequenceEqual([firstMod]) &&
    firstInstalled.ModRevisions.Count == 1 && File.Exists(firstInstalled.ModRevisions[0].Snapshot),
    "single mod install creates its private revision");
Require(ModCatalog.Conflicts(firstInstalled, [secondMod]).Single().Tag == "武器外观",
    "second mod with same tag warns");
Require(ModCatalog.Conflicts(firstInstalled, [firstMod]).Length == 0, "same installed mod does not warn");
var duplicate = CreateMod(root, a.Id, "duplicate.vpkmod", ("mods/model.txt", "collision"u8.ToArray()));
installer.Import(a, [duplicate]);
var conflictBlocked = false;
try { installer.ChangeMods(a, [duplicate]); }
catch (InvalidOperationException) { conflictBlocked = true; }
Require(conflictBlocked && installer.Read(a.Id).ModRevisions.Count == 1 &&
    installer.Read(a.Id).Installed!.Mods.SequenceEqual([firstMod]), "real resource conflict rolls back and clears orphan snapshot");
installer.DeleteMod(a.Id, duplicate);
installer.ChangeMods(a, [secondMod]);
var result = new Vpk(aIndex);
using (var target = new Resource { FileName = "scripts/example.vdata_c" })
{
    target.Read(new MemoryStream(result.Entries["scripts/example.vdata_c"].Read(10000)));
    Require(((BinaryKV3)target.DataBlock!).Data["message"].ToString() == "new", "nested patch applied");
}
Require(result.Entries["mods/model.txt"].Read(1000).AsSpan().SequenceEqual("model"u8), "first package");
Require(result.Entries["mods/shader.txt"].Read(1000).AsSpan().SequenceEqual("shader"u8), "second package");
Require(result.Entries["original.txt"].Archive == 0, "original shard reused");
Require(File.ReadAllBytes(bIndex).AsSpan().SequenceEqual(originalB), "second project unchanged");
var previousShards = installer.Read(a.Id).Installed!.Parts;
installer.Install(a);
Require(installer.Read(a.Id).Installed!.Parts.SequenceEqual(previousShards), "reuse unchanged mod data");
var firstRevision = installer.Read(a.Id).ModRevisions.Single(revision => revision.Key == firstMod).Snapshot;
File.Move(firstMod, firstMod + ".moved");
Require(installer.DescribeLocalMod(a.Id, firstMod).LocalFile == originalBackup, "backup details survive moving original source");
installer.ChangeMods(a, [secondMod], remove: true);
var firstOnly = new Vpk(aIndex);
Require(firstOnly.Entries.ContainsKey("mods/model.txt") && !firstOnly.Entries.ContainsKey("mods/shader.txt"),
    "uninstall second mod preserves first from snapshot with original source offline");
Require(installer.Read(a.Id).ModRevisions.Count == 2, "uninstalled snapshots remain available for reinstall");
installer.ChangeMods(a, [secondMod]);
installer.ChangeMods(a, [firstMod], remove: true);
using (var target = new Resource { FileName = "scripts/example.vdata_c" })
{
    var shaderOnly = new Vpk(aIndex);
    target.Read(new MemoryStream(shaderOnly.Entries["scripts/example.vdata_c"].Read(10000)));
    Require(((BinaryKV3)target.DataBlock!).Data["message"].ToString() == "old" &&
        shaderOnly.Entries.ContainsKey("mods/shader.txt"), "uninstall removes the mod's patch while keeping the other mod");
}
installer.ChangeMods(a, [firstMod]);
Require(installer.Read(a.Id).Installed!.Mods.Length == 2, "reinstall from offline source snapshot");
var replacement = CreateMod(root, a.Id, "model-new-source.vpkmod", ("mods/model.txt", "new revision"u8.ToArray()));
Require(ModPackage.Read(replacement).HasCover == true && ModPackage.ReadCover(replacement) is { Length: > 0 } &&
    ModPackage.ReadCover(secondMod) == null, "embedded cover available without unpacking");
var conflictingUpdate = CreateMod(root, a.Id, "model-conflict.vpkmod", ("mods/shader.txt", "conflict"u8.ToArray()));
var indexBeforeUpdate = File.ReadAllBytes(aIndex);
installer.RebuildModBaseline(a.Id, firstMod, installer.InspectModBaseline(a.Id, firstMod, conflictingUpdate));
var conflictProjectCopy = ModCatalog.Source(installer.Read(a.Id), firstMod);
var updateRejected = false;
try { installer.ChangeMods(a, [firstMod], update: true); }
catch (InvalidOperationException error) when (error.Message.Contains("同时提供文件")) { updateRejected = true; }
Require(updateRejected && File.Exists(firstRevision) && File.Exists(conflictProjectCopy) &&
    File.ReadAllBytes(aIndex).AsSpan().SequenceEqual(indexBeforeUpdate), "failed application preserves installed index and pinned revision");
var replacementFingerprint = ModVersions.Identify(replacement);
installer.RebuildModBaseline(a.Id, firstMod, installer.InspectModBaseline(a.Id, firstMod, replacement));
var newFile = ModCatalog.Source(installer.Read(a.Id), firstMod);
Require(ModCatalog.Tags(installer.Read(a.Id), firstMod).Contains("演示标签") && newFile != replacement && File.Exists(newFile) &&
    installer.Read(a.Id).ModBaselines[firstMod].Fingerprint == replacementFingerprint && File.Exists(firstRevision),
    "confirmed rebuild keeps identity, labels and installed version");
installer.ChangeMods(a, [firstMod], update: true);
Require(!File.Exists(firstRevision) && new Vpk(aIndex).Entries["mods/model.txt"].Read(100).AsSpan().SequenceEqual("new revision"u8),
    "explicit apply installs the current verified project version and releases the unused previous project file");
var oldFormat = installer.Read(a.Id);
oldFormat.Installed = oldFormat.Installed! with { Revisions = null };
installer.Save(a.Id, oldFormat);
var oldNeedsConsent = false;
try { installer.ChangeMods(a, [secondMod], remove: true); }
catch (InvalidOperationException) { oldNeedsConsent = true; }
Require(oldNeedsConsent && installer.Read(a.Id).Installed!.Mods.Length == 2, "legacy selection requires confirmation");
installer.ChangeMods(a, [secondMod], remove: true, allowLegacyRebuild: true);
Require(installer.Read(a.Id).Installed!.Mods.SequenceEqual([firstMod]), "confirmed legacy rebuild retains other mod");

var beforeUpgrade = installer.Read(a.Id);
var aRecord = Path.Combine(installer.Storage, a.Id.ToString(), "state.json");
var savedSettings = Path.Combine(installer.Storage, "settings.json");
var watched = new[] { aRecord, savedSettings, aIndex, beforeUpgrade.Baseline!.Snapshot }
    .Concat(beforeUpgrade.ModRevisions.Select(revision => revision.Snapshot))
    .Concat(beforeUpgrade.Installed!.Parts.Select(part => Path.Combine(a.Directory, part.Name)))
    .ToDictionary(path => path, File.ReadAllBytes);
File.WriteAllText(Path.Combine(installer.Storage, "app-version"), "0.3.0");
UpgradeRecords.Prepare(installer.Storage, new Version(0, 4, 0));
var metadataBackup = UpgradeRecords.BackupPath(installer.Storage);
using (var archive = System.IO.Compression.ZipFile.OpenRead(metadataBackup))
{
    Require(archive.GetEntry("settings.json") != null && archive.GetEntry($"{a.Id}/state.json") != null,
        "upgrade backs up settings and project metadata");
    Require(archive.Entries.All(entry => !entry.FullName.Contains(".vpk", StringComparison.OrdinalIgnoreCase)),
        "upgrade does not copy asset files");
}
Require(watched.All(file => File.ReadAllBytes(file.Key).AsSpan().SequenceEqual(file.Value)),
    "upgrade preserves settings, project records, workshop index, baseline, active shards and Mod snapshots");
var upgradedInstaller = new Installer(installer.Storage, library.Resolve, Console.WriteLine);
Require(upgradedInstaller.Read(a.Id).Installed!.Mods.SequenceEqual([firstMod]) &&
    ModCatalog.Tags(upgradedInstaller.Read(a.Id), firstMod).Contains("演示标签"), "new version reopens installed mods and tags");
File.SetLastWriteTimeUtc(metadataBackup, DateTime.UtcNow.AddDays(-1));
var backupTimestamp = File.GetLastWriteTimeUtc(metadataBackup);
UpgradeRecords.Prepare(installer.Storage, new Version(0, 4, 0, 0));
Require(File.GetLastWriteTimeUtc(metadataBackup) == backupTimestamp, "same version reuses existing upgrade backup");
var downgraded = false;
try { UpgradeRecords.Prepare(installer.Storage, new Version(0, 3, 0)); }
catch (InvalidOperationException) { downgraded = true; }
Require(downgraded, "older version cannot overwrite newer data through upgrade service");

installer.Restore(a);
Require(File.ReadAllBytes(aIndex).AsSpan().SequenceEqual(originalA), "original index restored byte for byte");
Require(Directory.GetFiles(a.Directory, "*.vpk").Length == 2, "managed shards cleaned");
Require(installer.Read(a.Id).Selected.Count == 2, "selections retained");
Require(!Directory.EnumerateFiles(locations.Cache, "*", SearchOption.AllDirectories).Any(), "install cache released");
installer.Install(a);
Require(installer.Read(a.Id).Installed != null, "reinstall");
SetVersions("333", "222");
var refreshed = new Installer(Path.Combine(root, "state"), library.Resolve, Console.WriteLine);
Require(refreshed.Refresh(library.Resolve(a.Id)).Installed == null, "update after closed");
Require(refreshed.Refresh(library.Resolve(b.Id)).Baseline!.Version == "222", "other baseline unchanged");
Require(refreshed.Read(a.Id).Baseline!.Version == "111", "updated baseline needs confirmation");
var deniedModdedBaseline = false;
try { refreshed.Establish(library.Resolve(a.Id)); }
catch (InvalidOperationException) { deniedModdedBaseline = true; }
Require(deniedModdedBaseline, "old modded index never becomes new version baseline");
File.WriteAllBytes(aIndex, originalA);
var updatedA = library.Resolve(a.Id);
refreshed.Establish(updatedA);
Require(refreshed.Read(a.Id).Baseline!.Version == "333", "new baseline only after explicit establishment");
Require(Directory.GetFiles(a.Directory, "*.vpk").Length == 2, "old shards cleaned after Steam update");
var originalBTree = new Vpk(bIndex);
var singleFile = Path.Combine(b.Directory, "custom.vpk");
Vpk.WriteIndex(singleFile, originalBTree.Entries.Values, null, flatten: true);
File.Delete(bIndex);
File.Delete(Path.Combine(b.Directory, Vpk.PartName(b.Id.ToString(), 0)));
var originalSingle = File.ReadAllBytes(singleFile);
SetVersions("333", "444");
b = library.Resolve(b.Id);
refreshed.Establish(b);
var singleMod = CreateMod(root, b.Id, "single.vpkmod", ("mods/extra.txt", "standalone"u8.ToArray()));
refreshed.Import(b, [singleMod]);
refreshed.Install(b);
Require(new Vpk(singleFile).Entries["mods/extra.txt"].Read(100).AsSpan().SequenceEqual("standalone"u8), "single VPK install");
refreshed.Restore(b);
Require(File.ReadAllBytes(singleFile).AsSpan().SequenceEqual(originalSingle), "single VPK restored");
var singleRevision = refreshed.Read(b.Id).ModRevisions.Single();
refreshed.DeleteMod(b.Id, singleMod);
Require(File.Exists(singleMod) && !File.Exists(singleRevision.Snapshot) && refreshed.Read(b.Id).Imported.Count == 0,
    "remove from management releases the snapshot and preserves its source");
Console.WriteLine("PASS · individual install/uninstall, pinned revisions, patch rollback, tags, source replacement, legacy consent, batch, restore, isolation.");

static void Require(bool result, string label)
{
    if (!result)
        throw new Exception("FAILED · " + label);
}

static string CreateOriginal(WorkshopItem item)
{
    var part = Path.Combine(item.Directory, Vpk.PartName(item.Id.ToString(), 0));
    var data = KVObject.Collection();
    data["message"] = new KVObject("old");
    using var parent = new Resource { FileName = "scripts/example.vdata_c" };
    var kv = new BinaryKV3(data, new KV3ID("generic", new Guid("7412167c-06e9-4698-aff2-e63eb59037e7")), BlockType.DATA)
        { Resource = parent };
    using var block = new MemoryStream();
    kv.Serialize(block);
    using var resource = new MemoryStream();
    using var output = new BinaryWriter(resource, Encoding.UTF8, true);
    output.Write(checked((uint)(28 + block.Length)));
    output.Write((ushort)12);
    output.Write((ushort)0);
    output.Write(8u);
    output.Write(1u);
    output.Write("DATA"u8);
    output.Write(8u);
    output.Write((uint)block.Length);
    block.WriteTo(resource);
    var content = resource.ToArray();
    using (var shard = File.Create(part))
    {
        shard.Write("unchanged"u8);
        shard.Write(content);
    }
    var index = Path.Combine(item.Directory, $"{item.Id}_dir.vpk");
    Vpk.WriteIndex(index, [
        new("original.txt", Crc32.HashToUInt32("unchanged"u8), 0, 0, 9, [], part, 0),
        new("scripts/example.vdata_c", Crc32.HashToUInt32(content), 0, 9, (uint)content.Length, [], part, 9)
    ], null);
    return index;
}

static string CreateMod(string root, ulong id, string file, params (string Name, byte[] Data)[] files)
{
    var index = Path.Combine(root, Guid.NewGuid().ToString("N") + ".vpk");
    var entries = new List<VpkEntry>();
    long offset = 0;
    foreach (var (name, data) in files)
    {
        // Valve permits complete small entries in the preload area.
        entries.Add(new(name, Crc32.HashToUInt32(data), Vpk.Inline, (uint)offset, 0, data, index, offset));
    }
    Vpk.WriteIndex(index, entries, null);
    var wrapped = Path.Combine(root, file);
    using var outer = File.Create(wrapped);
    using var header = new BinaryWriter(outer, Encoding.UTF8, true);
    header.Write(21253965u);
    header.Write(730UL);
    header.Write(1);
    header.Write(id);
    header.Write((ushort)0);
    using var lz4 = LZ4Stream.Encode(outer, leaveOpen: true);
    using var payload = new BinaryWriter(lz4, Encoding.UTF8, true);
    payload.Write(file);
    payload.Write("Test");
    payload.Write(0UL);
    var cover = file == "model-new-source.vpkmod"
        ? Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/5iQAAAAASUVORK5CYII=")
        : [];
    if(file is "训练场光照.vpkmod" or "地图地表.vpkmod" or "场景纹理.vpkmod") cover = PreviewArt(file);
    payload.Write(cover.Length);
    payload.Write(cover);
    using var inner = File.OpenRead(index);
    payload.Write(inner.Length);
    inner.CopyTo(lz4);
    return wrapped;
}

static byte[] PreviewArt(string file)
{
    // Deterministic package-cover test fixture: not a game asset or a product illustration.
    var width=124;var height=126;var stride=width*4;var pixels=new byte[width*height*4];
    var theme=file.StartsWith("训练")?0:file.StartsWith("地图")?1:2;
    for(var y=0;y<height;y++)for(var x=0;x<width;x++)
    {
        var j=y*stride+x*4;
        var road=Math.Abs(x-width/2)<(y+10)/6;var grid=(x%20<=1||y%20<=1);
        var a=(y>57+x/9&&Math.Abs(x-75)<28)||(y>72-x/8&&Math.Abs(x-31)<25);
        var s=road?57:a?32:grid?39:20;
        pixels[j]=(byte)(32+s+theme*24);pixels[j+1]=(byte)(50+s+theme*9);pixels[j+2]=(byte)(34+s+(theme==1?40:10));pixels[j+3]=255;
    }
    var bitmap=System.Windows.Media.Imaging.BitmapSource.Create(width,height,96,96,System.Windows.Media.PixelFormats.Bgra32,null,pixels,stride);
    var png=new System.Windows.Media.Imaging.PngBitmapEncoder();png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
    using var output=new MemoryStream();png.Save(output);return output.ToArray();
}
