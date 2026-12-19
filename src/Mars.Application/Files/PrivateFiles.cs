using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mars.Library;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Files;

public sealed record PreparedUpload(Guid Id, string OriginalName, long SizeBytes, string MediaType, byte[] Sha256);

public sealed class PrivateFileValidationException(string message) : Exception(message);

public sealed class PrivateFiles(
    IConfiguration configuration,
    IWebHostEnvironment environment,
    TimeProvider time,
    ILogger<PrivateFiles> logger)
{
    public const long MaximumFileBytes = 20 * 1024 * 1024;
    public const long MaximumBatchBytes = 50 * 1024 * 1024;
    public const int MaximumFiles = 5;
    public const string PdfMediaType = "application/pdf";
    public const string JpegMediaType = "image/jpeg";
    public const string PngMediaType = "image/png";
    private static readonly TimeSpan OrphanAge = TimeSpan.FromDays(1);
    private static readonly object MultipartConfigurationLock = new();

    private readonly PrivateFilePaths paths = new(configuration, environment);
    private readonly SemaphoreSlim decoder = new(1);
    private string? multipartTemp;

    public void ConfigureMultipartTemp()
    {
        const string variable = "ASPNETCORE_TEMP";
        lock (MultipartConfigurationLock)
        {
            var configured = Environment.GetEnvironmentVariable(variable);
            multipartTemp = paths.ConfigureMultipartTemp(configured, environment);
            if (configured is null)
                Environment.SetEnvironmentVariable(variable, multipartTemp);
        }
    }

    public async Task<IReadOnlyList<PreparedUpload>> PrepareAsync(IEnumerable<IFormFile> files,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var uploads = files.Take(MaximumFiles + 1).ToArray();
        if (uploads.Length > MaximumFiles)
            throw new PrivateFileValidationException("За одну отправку можно загрузить до 5 файлов.");

        var staged = new List<StagedFile>();
        var prepared = new List<PreparedUpload>();
        long totalBytes = 0;
        try
        {
            foreach (var file in uploads)
            {
                cancellation.ThrowIfCancellationRequested();
                var name = SafeFileName(file.FileName, prepared.Count + 1);
                var type = MediaType(name);
                var id = Guid.NewGuid();
                if (file.Length > MaximumFileBytes)
                    throw Invalid(name, "допустимо до 20 МиБ на файл.");
                if (file.Length > MaximumBatchBytes - totalBytes)
                    throw Invalid(name, "общий размер файлов одной отправки должен быть не больше 50 МиБ.");
                try
                {
                    var stage = CreateStage(id);
                    staged.Add(stage);
                    var (size, sha256) = await WriteAsync(file, stage, name, totalBytes, cancellation);
                    totalBytes += size;
                    await decoder.WaitAsync(cancellation);
                    try
                    {
                        PrivateFileFormats.ValidateAndPreview(stage.Directory, type, cancellation);
                    }
                    catch (InvalidDataException error)
                    {
                        throw Invalid(name, error.Message);
                    }
                    finally
                    {
                        decoder.Release();
                    }
                    prepared.Add(new(id, name, size, type, sha256));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.LogError("Private upload {ObjectId} could not be staged ({ErrorType}).",
                        id, error.GetType().Name);
                    throw Invalid(name, "не удалось записать файл. Повторите попытку позже.");
                }
            }

            PrivateFilePaths.EnsureDirectory(paths.Objects);
            for (var i = 0; i < staged.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var file = prepared[i];
                try
                {
                    var stage = staged[i];
                    PrivateFilePaths.EnsureDirectory(stage.Directory);
                    Directory.SetLastWriteTimeUtc(stage.Directory, time.GetUtcNow().UtcDateTime);
                    Directory.Move(stage.Directory, paths.Object(file.Id));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.LogError("Private upload {ObjectId} could not be finalized ({ErrorType}).",
                        file.Id, error.GetType().Name);
                    throw Invalid(file.OriginalName, "не удалось разместить файл. Повторите попытку позже.");
                }
            }
            return prepared;
        }
        finally
        {
            foreach (var stage in staged)
                CloseStage(stage);
        }
    }

    public async Task LockForCommitAsync(MarsDbContext db, IEnumerable<PreparedUpload> files,
        CancellationToken cancellation)
    {
        var ordered = files.OrderBy(file => LockKey(file.Id)).ToArray();
        if (ordered.Length > 0 && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Private uploads must be confirmed within a database transaction.");
        foreach (var file in ordered)
        {
            await LockObjectAsync(db, file.Id, cancellation);
            await using var original = await OpenAsync(file.Id, file.MediaType, false, cancellation);
            await using var preview = IsImage(file.MediaType)
                ? await OpenAsync(file.Id, file.MediaType, true, cancellation)
                : null;
            if (original is null || original.Length != file.SizeBytes || (IsImage(file.MediaType) && preview is null))
                throw Invalid(file.OriginalName, "файл отсутствует в хранилище. Загрузите его заново.");
        }
    }

    public Task<Stream?> OpenAsync(Guid id, string mediaType, bool thumbnail, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (id == Guid.Empty || (mediaType != PdfMediaType && !IsImage(mediaType)) ||
            (thumbnail && !IsImage(mediaType)))
            return Task.FromResult<Stream?>(null);

        try
        {
            var directory = paths.Object(id);
            PrivateFilePaths.EnsureDirectory(directory);
            var path = thumbnail ? PrivateFilePaths.Thumbnail(directory) : PrivateFilePaths.Original(directory);
            if (!PrivateFilePaths.CheckFile(path))
                throw new FileNotFoundException();
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > 0)
                return Task.FromResult<Stream?>(stream);
            stream.Dispose();
            throw new IOException("Empty private object.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Private object {ObjectId} could not be opened (preview {IsPreview}, {ErrorType}).",
                id, thumbnail, error.GetType().Name);
            return Task.FromResult<Stream?>(null);
        }
    }

    public async Task<int> CleanupOnceAsync(MarsDbContext db, CancellationToken cancellation)
    {
        var cutoff = time.GetUtcNow().UtcDateTime - OrphanAge;
        PrivateFilePaths.EnsureDirectory(paths.Temporary);
        PrivateFilePaths.EnsureDirectory(paths.Objects);
        var candidates = CandidateIds(paths.Temporary, temporary: true, cutoff, cancellation)
            .Concat(CandidateIds(paths.Objects, temporary: false, cutoff, cancellation)).Distinct();
        var deleted = 0;
        foreach (var id in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            var (active, lease) = TryTakeLease(id);
            if (active)
                continue;
            using (lease)
            {
                await using var transaction =
                    await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellation);
                await LockObjectAsync(db, id, cancellation);
                if (!await db.Attachments.AnyAsync(file => file.Id == id, cancellation))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var removedStage = TryDeleteExpiredDirectory(paths.Stage(id), cutoff);
                    var removedObject = TryDeleteExpiredDirectory(paths.Object(id), cutoff);
                    if (removedStage || removedObject)
                        deleted++;
                }
            }
            RemoveExpiredLease(id, cutoff);
        }
        return deleted;
    }

    public int CleanupMultipartTemp(CancellationToken cancellation)
    {
        if (multipartTemp is not { } directory)
            return 0;
        PrivateFilePaths.EnsureDirectory(directory);
        const string prefix = "ASPNETCORE_";
        const string suffix = ".tmp";
        var cutoff = time.GetUtcNow().UtcDateTime - OrphanAge;
        var deleted = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellation.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Length != prefix.Length + 36 + suffix.Length ||
                !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(prefix.Length, 36), "D", out var id) ||
                !IsExpired(path, lease: true, cutoff))
                continue;
            try
            {
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (!IsExpired(path, lease: true, cutoff))
                        continue;
                }
                File.Delete(path);
                deleted++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug("Private cleanup skipped multipart spool {SpoolId} ({ErrorType}).",
                    id, error.GetType().Name);
            }
        }
        return deleted;
    }

    internal static bool IsImage(string mediaType) => mediaType is JpegMediaType or PngMediaType;

    private static string MediaType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => PdfMediaType,
        ".jpg" or ".jpeg" => JpegMediaType,
        ".png" => PngMediaType,
        _ => throw Invalid(name, "допустимы файлы PDF, JPEG и PNG.")
    };

    private static string SafeFileName(string input, int fileNumber)
    {
        var name = input[(Math.Max(input.LastIndexOf('/'), input.LastIndexOf('\\')) + 1)..].Trim();
        var length = name.EnumerateRunes().Count();
        if (length is < 1 or > 180 || name is "." or ".." ||
            name.Any(character => character is '<' or '>' or ':' or '"' or '|' or '?' or '*') ||
            name.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                rune == Rune.ReplacementChar))
            throw new PrivateFileValidationException(
                $"Файл № {fileNumber}: имя должно содержать от 1 до 180 символов без управляющих и специальных знаков.");
        return name;
    }

    private static PrivateFileValidationException Invalid(string name, string reason) => new($"Файл «{name}»: {reason}");

    private StagedFile CreateStage(Guid id)
    {
        PrivateFilePaths.EnsureDirectory(paths.Temporary);
        var lockFile = paths.Lease(id);
        var lease = new FileStream(lockFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var directory = paths.Stage(id);
            if (PrivateFilePaths.Exists(directory))
                throw new IOException("Private object already exists.");
            PrivateFilePaths.EnsureDirectory(directory, create: true);
            return new(id, directory, lockFile, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static async Task<(long Size, byte[] Sha256)> WriteAsync(IFormFile file, StagedFile stage,
        string name, long priorBytes, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = file.OpenReadStream();
        await using var output = new FileStream(PrivateFilePaths.Original(stage.Directory), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long size = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellation)) != 0)
            {
                size += read;
                if (size > MaximumFileBytes)
                    throw Invalid(name, "допустимо до 20 МиБ на файл.");
                if (size + priorBytes > MaximumBatchBytes)
                    throw Invalid(name, "общий размер файлов одной отправки должен быть не больше 50 МиБ.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
                hash.AppendData(buffer.AsSpan(0, read));
            }
            if (size == 0)
                throw Invalid(name, "пустой файл.");
            cancellation.ThrowIfCancellationRequested();
            output.Flush(flushToDisk: true);
            return (size, hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void CloseStage(StagedFile stage)
    {
        using (stage.Lease)
        {
            try
            {
                DeleteStageDirectory(stage.Directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Private staging {ObjectId} remains for cleanup ({ErrorType}).",
                    stage.Id, error.GetType().Name);
            }
        }
        try
        {
            PrivateFilePaths.EnsureDirectory(paths.Temporary);
            if (PrivateFilePaths.CheckFile(stage.LockFile))
                File.Delete(stage.LockFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Private staging lease {ObjectId} remains for cleanup ({ErrorType}).",
                stage.Id, error.GetType().Name);
        }
    }

    private IEnumerable<Guid> CandidateIds(string directory, bool temporary, DateTime cutoff,
        CancellationToken cancellation)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            cancellation.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            var isLease = temporary && name.EndsWith(".lease", StringComparison.Ordinal);
            var idText = isLease ? name[..^6] : name;
            if (!Guid.TryParseExact(idText, "N", out var id) || id == Guid.Empty || id.ToString("N") != idText)
                continue;
            if (IsExpired(path, isLease, cutoff))
                yield return id;
        }
    }

    private bool IsExpired(string path, bool lease, DateTime cutoff)
    {
        try
        {
            return lease
                ? PrivateFilePaths.CheckFile(path) && File.GetLastWriteTimeUtc(path) < cutoff
                : PrivateFilePaths.WriteTime(path) is { } written && written < cutoff;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Private cleanup skipped an unsafe or inaccessible entry ({ErrorType}).",
                error.GetType().Name);
            return false;
        }
    }

    private (bool Active, FileStream? Lease) TryTakeLease(Guid id)
    {
        var path = paths.Lease(id);
        try
        {
            PrivateFilePaths.EnsureDirectory(paths.Temporary);
            if (!PrivateFilePaths.CheckFile(path))
                return (false, null);
            return (false, new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        }
        catch (FileNotFoundException)
        {
            return (false, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Private cleanup could not obtain staging lease {ObjectId} ({ErrorType}).",
                id, error.GetType().Name);
            return (true, null);
        }
    }

    private bool TryDeleteExpiredDirectory(string directory, DateTime cutoff)
    {
        if (!IsExpired(directory, lease: false, cutoff))
            return false;
        try
        {
            DeleteStageDirectory(directory);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Private cleanup could not delete an orphan ({ErrorType}).", error.GetType().Name);
            return false;
        }
    }

    private void RemoveExpiredLease(Guid id, DateTime cutoff)
    {
        var path = paths.Lease(id);
        try
        {
            PrivateFilePaths.EnsureDirectory(paths.Temporary);
            if (IsExpired(path, lease: true, cutoff))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Private cleanup could not remove lease {ObjectId} ({ErrorType}).",
                id, error.GetType().Name);
        }
    }

    private static void DeleteStageDirectory(string directory)
    {
        if (!PrivateFilePaths.Exists(directory))
            return;
        PrivateFilePaths.EnsureDirectory(directory);
        var contents = Directory.GetFileSystemEntries(directory);
        foreach (var path in contents)
        {
            if (Path.GetFileName(path) is not ("original" or "thumbnail"))
                throw new IOException("Unexpected private directory content.");
            PrivateFilePaths.CheckFile(path);
        }
        foreach (var path in contents)
            File.Delete(path);
        Directory.Delete(directory);
    }

    private static long LockKey(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return BinaryPrimitives.ReadInt64LittleEndian(bytes) ^ BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
    }

    private static Task<int> LockObjectAsync(MarsDbContext db, Guid id, CancellationToken cancellation) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey(id)})", cancellation);

    private sealed record StagedFile(Guid Id, string Directory, string LockFile, FileStream Lease);
}
