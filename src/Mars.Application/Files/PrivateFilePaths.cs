using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Mars.Application.Files;

internal sealed class PrivateFilePaths
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                                  UnixFileMode.UserExecute;
    private readonly string root;
    public string Temporary { get; }
    public string Objects { get; }

    public PrivateFilePaths(IConfiguration configuration, IWebHostEnvironment environment)
    {
        root = ValidatePath(configuration["PrivateFiles:Root"] ?? DefaultPath("private-files"), environment);
        Temporary = Path.Combine(root, "temporary");
        Objects = Path.Combine(root, "objects");
        try
        {
            EnsurePrivateRoot(root);
            EnsureDirectory(Temporary, create: true);
            CheckPrivateMode(Temporary);
            EnsureDirectory(Objects, create: true);
            CheckPrivateMode(Objects);
            ProbeWritable(Temporary);
            ProbeWritable(Objects);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Закрытое хранилище файлов недоступно или настроено небезопасно.");
        }
    }

    public string ConfigureMultipartTemp(string? configured, IWebHostEnvironment environment)
    {
        var path = ValidatePath(configured ?? DefaultPath("multipart"), environment);
        if (Overlaps(path, root))
            throw new InvalidOperationException("Временный каталог ASP.NET должен быть отдельным от хранилища файлов.");
        try
        {
            EnsurePrivateRoot(path);
            ProbeWritable(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Временный каталог ASP.NET недоступен или настроен небезопасно.");
        }
        return path;
    }

    public string Stage(Guid id) => Path.Combine(Temporary, id.ToString("N"));
    public string Object(Guid id) => Path.Combine(Objects, id.ToString("N"));
    public string Lease(Guid id) => Path.Combine(Temporary, id.ToString("N") + ".lease");

    public static string Original(string directory) => Path.Combine(directory, "original");
    public static string Thumbnail(string directory) => Path.Combine(directory, "thumbnail");

    public static void EnsureDirectory(string path, bool create = false)
    {
        foreach (var directory in Ancestors(path).Reverse())
        {
            if (TryAttributes(directory) is not { } attributes)
            {
                if (!create)
                    throw new DirectoryNotFoundException();
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(directory);
                else
                    Directory.CreateDirectory(directory, PrivateDirectory);
                attributes = File.GetAttributes(directory);
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Unsafe private directory.");
        }
    }

    public static bool CheckFile(string path)
    {
        if (TryAttributes(path) is not { } attributes)
            return false;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Unsafe private file.");
        return true;
    }

    public static DateTime? WriteTime(string directory)
    {
        if (!Exists(directory))
            return null;
        EnsureDirectory(directory);
        return Directory.GetLastWriteTimeUtc(directory);
    }

    public static bool Exists(string path) => TryAttributes(path) is not null;

    private static IEnumerable<string> Ancestors(string path)
    {
        for (string? directory = path; directory is not null; directory = Path.GetDirectoryName(directory))
            yield return directory;
    }

    private static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                && !Path.IsPathRooted(relative);
    }

    private static bool Overlaps(string first, string second) => Contains(first, second) || Contains(second, first);

    private static string DefaultPath(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mars", name);

    private static string ValidatePath(string path, IWebHostEnvironment environment)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException("Укажите абсолютный путь к закрытому каталогу файлов.");
        var candidate = NormalizePath(path);
        var applicationRoots = new[] { environment.ContentRootPath, environment.WebRootPath, AppContext.BaseDirectory }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath).ToArray();
        var forbidden = applicationRoots.Concat(applicationRoots.SelectMany(Ancestors).Where(directory =>
            Exists(Path.Combine(directory, ".git"))));
        if (forbidden.Any(root => Overlaps(root, candidate)) || Contains(candidate, Path.GetPathRoot(candidate)!))
            throw new InvalidOperationException(
                "Закрытый каталог файлов должен находиться за пределами приложения, публичных файлов и репозитория.");
        return candidate;
    }

    private static void EnsurePrivateRoot(string path)
    {
        if (!Exists(path) && OperatingSystem.IsWindows())
        {
            EnsureDirectory(Path.GetDirectoryName(path)!, create: true);
            CreateWindowsRoot(path);
        }
        EnsureDirectory(path, create: !OperatingSystem.IsWindows());
        CheckPrivateMode(path);
    }

    private static string NormalizePath(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!OperatingSystem.IsWindows())
            return fullPath;
        var drive = Path.GetPathRoot(fullPath)!;
        if (fullPath[drive.Length..].Split(Path.DirectorySeparatorChar).Any(component =>
                component.EndsWith('.') || component.EndsWith(' ') || component.Contains(':')))
            throw new InvalidOperationException("PrivateFiles:Root содержит недопустимое имя каталога.");

        var suffix = new Stack<string>();
        var existing = fullPath;
        while (!Exists(existing) && Path.GetDirectoryName(existing) is { } parent)
        {
            suffix.Push(Path.GetFileName(existing));
            existing = parent;
        }
        var longPath = new StringBuilder(32768);
        var written = GetLongPathName(existing, longPath, (uint)longPath.Capacity);
        if (written == 0 || written >= longPath.Capacity)
            throw new InvalidOperationException("Не удалось проверить закрытый каталог файлов.");
        existing = longPath.ToString();
        foreach (var component in suffix)
            existing = Path.Combine(existing, component);
        return existing;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "GetLongPathNameW")]
    private static extern uint GetLongPathName(string path, StringBuilder longPath, uint capacity);

    private static FileAttributes? TryAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void CheckPrivateMode(string path)
    {
        if (OperatingSystem.IsWindows())
            CheckWindowsAcl(path);
        else if ((File.GetUnixFileMode(path) & ~PrivateDirectory) != 0)
            throw new IOException("Private directories must be accessible only to the service account.");
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier[] PermittedIdentities()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return
        [
            identity.User ?? throw new UnauthorizedAccessException(),
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        ];
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsRoot(string path)
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var identity in PermittedIdentities().Distinct())
            acl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        new DirectoryInfo(path).Create(acl);
    }

    [SupportedOSPlatform("windows")]
    private static void CheckWindowsAcl(string path)
    {
        const FileSystemRights objectRights = FileSystemRights.ReadData | FileSystemRights.Write |
            FileSystemRights.ExecuteFile | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        var trusted = PermittedIdentities();
        var rules = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (rules.OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & objectRights) != 0 && !trusted.Contains((SecurityIdentifier)rule.IdentityReference)))
            throw new IOException("Private directories grant access to an unexpected Windows identity.");
    }

    private static void ProbeWritable(string directory)
    {
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".probe");
        using var probe = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        probe.Flush(flushToDisk: true);
    }
}
