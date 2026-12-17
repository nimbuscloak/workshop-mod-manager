using System.Security.Cryptography;
using System.Text;

namespace WorkshopModManager;

// 每个 Mod 拥有自己的完整文件。旧 packages 目录仅用于只读兼容。
internal sealed class ProjectModFiles(string storage)
{
    public string Root(ulong id) => Path.Combine(StorageSettings.ProjectFolder(storage, id), "VPKMOD");
    private string HashedRoot(ulong id) => Path.Combine(StorageSettings.ProjectFolder(storage, id), "mods");

    private string Folder(ulong id, string key) => Path.Combine(HashedRoot(id),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant()))));

    // A readable basename is not part of the identity. Current and pinned SHA values are in state.json.
    public bool Owns(ulong id, string key, string? path) => path != null && Path.IsPathFullyQualified(path) &&
        Equal(Path.GetDirectoryName(Path.GetFullPath(path)), Root(id)) &&
        Path.GetExtension(path).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase);

    public string? ProjectDigest(ulong id, string key, string? path)
    {
        if (path == null)
            return null;
        if (CurrentDigest(id, key, path) is { } current)
            return current;
        // 0.10.2 stored the content digest as the filename in this same Mod folder.
        return Equal(Path.GetDirectoryName(path), Folder(id, key)) ? NamedDigest(path) : null;
    }

    private string? CurrentDigest(ulong id, string key, string path)
    {
        var container = Path.GetDirectoryName(path);
        if (container == null || !Equal(Path.GetDirectoryName(container), Folder(id, key)) ||
            !Path.GetExtension(path).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase))
            return null;
        var digest = Path.GetFileName(container);
        return IsDigest(digest) ? digest : null;
    }

    public string? LegacyDigest(ulong id, string? path) => path != null &&
        Equal(Path.GetDirectoryName(path), Path.Combine(StorageSettings.ProjectFolder(storage, id), "packages"))
        ? NamedDigest(path) : null;

    public string? InstalledDigest(ulong id, string key, ModRevision revision)
    {
        if (Owns(id, key, revision.Snapshot))
            return IsDigest(revision.Fingerprint) ? revision.Fingerprint : null;
        var named = ProjectDigest(id, key, revision.Snapshot) ?? LegacyDigest(id, revision.Snapshot);
        if (named != null)
        {
            return revision.Fingerprint == null || Equal(named, revision.Fingerprint) ? named : null;
        }
        return Equal(Path.GetDirectoryName(revision.Snapshot), Path.Combine(StorageSettings.ProjectFolder(storage, id), "mod-revisions")) &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(revision.Snapshot), "N", out _) &&
            Path.GetExtension(revision.Snapshot).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase) &&
            IsDigest(revision.Fingerprint) ? revision.Fingerprint : null;
    }

    public (ModPackage Package, ModFileBaseline Baseline, bool Created) CopyInto(ulong id, string key, ModPackage candidate,
        string? expectedFingerprint = null, Action<long>? progress = null)
    {
        var folder = Root(id);
        DataLocation.CheckPlain(storage, missingAllowed: true);
        CreateSafeFolder(storage);
        CreateSafeFolder(StorageSettings.ProjectFolder(storage, id));
        CreateSafeFolder(folder);
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.importing");
        var created = false;
        string? destination = null;
        try
        {
            var fingerprint = ModVersions.CopySnapshot(candidate.File, temporary, progress);
            if (new FileInfo(temporary).Length != candidate.Size || File.GetLastWriteTimeUtc(candidate.File) != candidate.Modified ||
                (expectedFingerprint != null && !Equal(fingerprint, expectedFingerprint)))
                throw new IOException($"原文件在复制或确认后发生变化，请重新选择：{candidate.File}");
            var package = ModPackage.Read(temporary);
            if (!package.WorkshopIds.Contains(id))
                throw new InvalidDataException("所选 VPKMOD 不属于当前工坊项目。");
            var original = ResolveOriginal(candidate, key);
            destination = PublishReadable(temporary, folder, FriendlyFilename(original, package.Name, folder));
            created = true;
            return (package with
            {
                File = destination, Modified = File.GetLastWriteTimeUtc(destination),
                OriginalFile = original,
                OriginalModified = candidate.OriginalModified ?? candidate.Modified
            }, new(fingerprint, package.Size), created);
        }
        catch
        {
            if (created)
                TryRemove(destination!);
            throw;
        }
        finally { TryRemove(temporary); }
    }

    // Only constrain ownership and location here. The directory name is never an integrity verdict.
    internal bool IsAuditLocation(ulong id, string key, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            !Path.GetExtension(path).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase)) return false;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        return dir != null && (Owns(id,key,path) || Equal(dir, Folder(id,key)) || Equal(Path.GetDirectoryName(dir), Folder(id,key)) ||
            Equal(dir, Path.Combine(StorageSettings.ProjectFolder(storage,id), "packages")));
    }

    public void ValidateReadablePath(ulong id, string path)
    {
        VerifyParents(id, path);
        RejectRedirect(path);
    }

    public FileStream OpenVerified(ulong id, string path, string fingerprint, long size)
    {
        ValidateReadablePath(id, path);
        var stream = File.OpenRead(path);
        try
        {
            if (stream.Length != size)
                throw new InvalidDataException($"项目 Mod 与基线大小不符，请检查或重建 Mod 基线：{path}");
            if (!Equal(ModVersions.Identify(stream), fingerprint))
                throw new InvalidDataException($"项目 Mod 与基线摘要不符，请检查或重建 Mod 基线：{path}");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public bool ReleaseIfUnused(ulong id, string key, string? path, ProjectState state)
    {
        if (!Owns(id, key, path) || path == null ||
            state.PackageInfo.Values.Any(mod => Equal(mod.File, path)) ||
            state.ModRevisions.Concat(state.Installed?.Revisions ?? [])
                .Concat(state.Pending?.Result?.Revisions ?? []).Concat(state.PreviousInstallation?.Revisions ?? [])
                .Concat(state.ArchivedTransactions.SelectMany(transaction => transaction.Result?.Revisions ?? []))
                .Any(revision => Equal(revision.Snapshot, path) || Equal(revision.Package.File, path)))
            return false;
        try
        {
            VerifyParents(id, path);
            if (File.Exists(path))
                RejectRedirect(path);
            return TryRemove(path);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal string MoveLegacyCopy(ulong id, string key, ModPackage package, string source, string expected,
        long length, CancellationToken cancel, Action<long>? progress = null)
    {
        ValidateReadablePath(id, source);
        if (new FileInfo(source).Length != length) throw new IOException("旧 Mod 副本大小与登记不符：" + source);
        var folder = Root(id);
        CreateSafeFolder(folder);
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.importing");
        try
        {
            DataTransfer.CopyVerified(source, temporary, cancel, Installer.AuditBytesPerSecond, expected, progress);
            return PublishReadable(temporary, folder, FriendlyFilename(ResolveOriginal(package, key), package.Name, folder));
        }
        finally { TryRemove(temporary); }
    }

    private static string PublishReadable(string temporary, string folder, string preferred)
    {
        var extension = Path.GetExtension(preferred);
        var stem = Path.GetFileNameWithoutExtension(preferred);
        for (var i = 1; i <= 100_000; i++)
        {
            var suffix = i == 1 ? "" : $" ({i})";
            var limit = Math.Min(stem.Length, 241 - suffix.Length);
            if (limit != 0 && char.IsHighSurrogate(stem[limit - 1])) limit--;
            var to = Path.Combine(folder, stem[..limit] + suffix + extension);
            try { File.Move(temporary, to); return to; }
            catch (IOException) when (File.Exists(to) || Directory.Exists(to)) { }
        }
        throw new IOException("同名 Mod 太多；请改用不同的文件名。");
    }

    private void VerifyParents(ulong id, string path)
    {
        var project = StorageSettings.ProjectFolder(storage, id);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!Equal(folder, project) &&
            !folder.StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Mod 文件不在此项目目录内。");
        DataLocation.CheckPlain(storage);
        RejectRedirect(project);
        for (var current = folder; !Equal(current, project); current = Path.GetDirectoryName(current)!)
            RejectRedirect(current);
    }

    private string? ResolveOriginal(ModPackage candidate, string key)
    {
        bool Original(string? path) => path != null && Path.GetExtension(path).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(storage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return Original(candidate.OriginalFile) ? candidate.OriginalFile :
            Original(candidate.File) ? candidate.File : Original(key) ? key : null;
    }

    internal static string FriendlyFilename(string? origin, string? title, string folder)
    {
        const string canonicalExtension = ".vpkmod";
        var name = origin == null ? null : Path.GetFileName(origin.Replace('\\', Path.DirectorySeparatorChar));
        var fromOrigin = !string.IsNullOrWhiteSpace(name);
        name = fromOrigin ? name : title;
        var hasExtension = name?.EndsWith(canonicalExtension, StringComparison.OrdinalIgnoreCase) == true;
        var extension = hasExtension && fromOrigin ? name![^canonicalExtension.Length..] : canonicalExtension;
        var stem = hasExtension ? name![..^canonicalExtension.Length] : name ?? "";
        var invalid = Path.GetInvalidFileNameChars();
        stem = new string(stem.Select(ch => char.IsControl(ch) || invalid.Contains(ch) || "<>:\"/\\|?*".Contains(ch) ? '_' : ch).ToArray())
            .TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(stem) || (!fromOrigin && stem.Length is >= 12 and <= 64 && stem.All(Uri.IsHexDigit)))
            stem = "Mod";

        // Fit the component limit and leave room for Explorer's shorter traditional path budget when practical.
        var max = Math.Clamp(250 - folder.Length - 2 - extension.Length, 8, 240);
        if (stem.Length > max)
        {
            if (char.IsHighSurrogate(stem[max - 1]))
                max--;
            stem = stem[..max].TrimEnd(' ', '.');
        }
        var first = stem.Split('.')[0].TrimEnd(' ');
        if (new[] { "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$" }.Contains(first, StringComparer.OrdinalIgnoreCase) ||
            (first.Length == 4 && (first.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(first[3])))
            stem = "_" + stem;
        return (stem.Length == 0 ? "Mod" : stem) + extension;
    }

    private static void CreateSafeFolder(string path)
    {
        Directory.CreateDirectory(path);
        RejectRedirect(path);
    }

    private static void RejectRedirect(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"项目 Mod 存储不能使用重定向文件或目录：{path}");
    }

    private static bool TryRemove(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool IsDigest(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
    private static string? NamedDigest(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return Path.GetExtension(path).Equals(".vpkmod", StringComparison.OrdinalIgnoreCase) && IsDigest(name) ? name : null;
    }
}
