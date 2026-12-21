using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using System.Security.Cryptography;

namespace BlazorWebForms.Infrastructure.SqlServer;

internal sealed class LocalFileStorage(BlazorWebFormsSqlServerOptions options) : IFileStorage
{
    public async Task<StoredFile> SaveAsync(FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var content = new MemoryStream(request.Content, writable: false);
        return await SaveStreamAsync(request, content, cancellationToken);
    }

    public async Task<StoredFile> SaveStreamAsync(FileUploadRequest request, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead) throw new ArgumentException("Upload stream must be readable.", nameof(content));
        if (!options.EnableLocalFileStorage)
        {
            throw new InvalidOperationException("Local file storage is disabled in current environment.");
        }

        var maxAllowedBytes = ResolveMaxAllowedBytes(request.MaxAllowedBytes);

        var storageRoot = Path.GetFullPath(options.StorageRoot);
        Directory.CreateDirectory(storageRoot);

        var originalName = Path.GetFileName(request.FileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(originalName))
        {
            originalName = "upload.bin";
        }

        var extension = Path.GetExtension(originalName);
        var safeExtension = string.IsNullOrWhiteSpace(extension)
            ? ".bin"
            : new string(extension.Where(c => char.IsLetterOrDigit(c) || c == '.').ToArray()).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(safeExtension) || safeExtension == ".")
        {
            safeExtension = ".bin";
        }

        ValidateExtension(safeExtension, request.AllowedExtensions);

        var contentType = NormalizeContentType(request.ContentType);
        ValidateMimeType(contentType, request.AllowedMimeTypes);
        var safeOriginalName = NormalizeOriginalFileName(originalName);
        var dateFolder = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyyMMdd");
        var storageName = $"{Guid.NewGuid():N}{safeExtension}";

        var relativePath = Path.Combine(dateFolder, storageName);
        var fullPath = ResolvePathUnderRoot(storageRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var created = false;
        try
        {
            await using var output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long length = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) != 0)
            {
                if (read > maxAllowedBytes - length)
                    throw new InvalidOperationException($"Uploaded file exceeds configured limit of {maxAllowedBytes} bytes.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                hash.AppendData(buffer, 0, read);
                length += read;
            }
            if (length == 0) throw new InvalidOperationException("Uploaded file content is empty.");
            await output.FlushAsync(cancellationToken);
            return new StoredFile
            {
                FileName = safeOriginalName,
                ContentType = contentType,
                Length = length,
                RelativePath = relativePath,
                Sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()
            };
        }
        catch (Exception ex)
        {
            if (created)
            {
                try { File.Delete(fullPath); }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    throw new AggregateException("Upload failed and its partial file could not be removed.", ex, cleanupException);
                }
            }
            throw;
        }
    }

    private long ResolveMaxAllowedBytes(long? requestMaxAllowedBytes)
    {
        if (options.DefaultMaxUploadBytes <= 0)
        {
            throw new InvalidOperationException("Default max upload size must be greater than zero.");
        }

        if (!requestMaxAllowedBytes.HasValue || requestMaxAllowedBytes.Value <= 0)
        {
            return options.DefaultMaxUploadBytes;
        }

        return Math.Min(options.DefaultMaxUploadBytes, requestMaxAllowedBytes.Value);
    }

    private static void ValidateExtension(string extension, IReadOnlyCollection<string> allowedExtensions)
    {
        if (allowedExtensions.Count == 0)
        {
            return;
        }

        var normalized = allowedExtensions
            .Select(NormalizeExtension)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (normalized.Count == 0)
        {
            return;
        }

        if (!normalized.Contains(extension))
        {
            throw new InvalidOperationException($"File extension '{extension}' is not allowed.");
        }
    }

    private static void ValidateMimeType(string contentType, IReadOnlyCollection<string> allowedMimeTypes)
    {
        if (allowedMimeTypes.Count == 0)
        {
            return;
        }

        var normalized = allowedMimeTypes
            .Select(value => value.Trim().ToLowerInvariant())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.Ordinal);

        if (normalized.Count == 0)
        {
            return;
        }

        if (!normalized.Contains(contentType))
        {
            throw new InvalidOperationException($"File content type '{contentType}' is not allowed.");
        }
    }

    private static string NormalizeExtension(string extension)
    {
        var value = extension.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value.StartsWith('.') ? value : $".{value}";
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "application/octet-stream";
        }

        var value = contentType.Trim().ToLowerInvariant();
        return value.Contains('/') ? value : "application/octet-stream";
    }

    private static string NormalizeOriginalFileName(string originalName)
    {
        var safeChars = originalName
            .Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' || c == ' ')
            .ToArray();

        var sanitized = new string(safeChars).Trim();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return "upload.bin";
        }

        return sanitized.Length > 200 ? sanitized[..200] : sanitized;
    }

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        if (!options.EnableLocalFileStorage)
        {
            throw new InvalidOperationException("Local file storage is disabled in current environment.");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException("Relative file path is required.");
        }

        var fullPath = ResolvePathUnderRoot(Path.GetFullPath(options.StorageRoot), relativePath);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Requested file was not found.", relativePath);
        }

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: true);
        return Task.FromResult(stream);
    }

    public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        if (!options.EnableLocalFileStorage)
        {
            throw new InvalidOperationException("Local file storage is disabled in current environment.");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Task.CompletedTask;
        }

        var fullPath = ResolvePathUnderRoot(Path.GetFullPath(options.StorageRoot), relativePath);

        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        return Task.CompletedTask;
    }

    public static string ComputeSha256Hex(byte[] content)
    {
        return Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
    }

    private static string ResolvePathUnderRoot(string storageRoot, string relativePath)
    {
        var normalizedRoot = storageRoot.EndsWith(Path.DirectorySeparatorChar)
            ? storageRoot
            : storageRoot + Path.DirectorySeparatorChar;

        var normalizedRelativePath = relativePath
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);

        var fullPath = Path.GetFullPath(Path.Combine(normalizedRoot, normalizedRelativePath));
        var relative = Path.GetRelativePath(normalizedRoot, fullPath);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Requested file path is invalid.");
        }

        return fullPath;
    }
}
