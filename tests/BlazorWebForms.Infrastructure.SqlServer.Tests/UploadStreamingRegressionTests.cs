using System.Security.Cryptography;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.Extensions.DependencyInjection;

internal static class UploadStreamingRegressionTests
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bwf-upload-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var services = new ServiceCollection();
            services.AddBlazorWebFormsSqlServer(options =>
            {
                options.StorageRoot = root;
                options.DefaultMaxUploadBytes = 150_000;
                options.MaxUploadsPerMinute = 1;
            });
            services.AddBlazorWebFormsCore();
            services.AddSingleton<ICurrentUserContext, TestUserContext>();
            await using var provider = services.BuildServiceProvider();
            var storage = provider.GetRequiredService<IFileStorage>();
            var request = new FileUploadRequest
            {
                FileName = "test.txt", ContentType = "text/plain", MaxAllowedBytes = 4,
                AllowedExtensions = ["txt"], AllowedMimeTypes = ["text/plain"]
            };
            byte[] data = [1, 2, 3, 4];
            await using (var stream = new ShortReadStream(data))
            {
                var saved = await storage.SaveStreamAsync(request, stream);
                Check(saved.Length == 4 && saved.FileName == "test.txt" && saved.ContentType == "text/plain", "Streaming metadata must match the upload.");
                Check(saved.Sha256 == Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), "Streaming hash must cover exactly the stored bytes.");
                Check((await File.ReadAllBytesAsync(Path.Combine(root, saved.RelativePath))).SequenceEqual(data), "Short reads must produce the complete file.");
                Check(stream.CanRead, "Storage must not dispose the caller's stream.");
            }
            var count = CountFiles(root);
            await FailsAsync<InvalidOperationException>(() => storage.SaveStreamAsync(request, new ShortReadStream([1, 2, 3, 4, 5])));
            await FailsAsync<InvalidOperationException>(() => storage.SaveStreamAsync(request, new ShortReadStream([])));
            await FailsAsync<IOException>(() => storage.SaveStreamAsync(request, new ShortReadStream(data, failAfterFirstRead: true)));
            using (var cancelled = new CancellationTokenSource())
            {
                await FailsAsync<OperationCanceledException>(() => storage.SaveStreamAsync(request, new ShortReadStream(data, cancelAfterFirstRead: cancelled), cancelled.Token));
            }
            Check(CountFiles(root) == count, "Failed, empty, oversized and cancelled uploads must remove their partial files.");
            await FailsAsync<InvalidOperationException>(() => storage.SaveStreamAsync(new FileUploadRequest { FileName = "bad.exe", AllowedExtensions = ["txt"] }, new ShortReadStream(data)));
            await FailsAsync<InvalidOperationException>(() => storage.SaveStreamAsync(new FileUploadRequest { FileName = "test.txt", ContentType = "text/plain", AllowedMimeTypes = ["image/png"] }, new ShortReadStream(data)));
            var legacy = await storage.SaveAsync(new FileUploadRequest { FileName = "legacy.txt", Content = data });
            Check(legacy.Length == data.Length && legacy.Sha256 == Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), "Byte-array callers must retain their metadata and content.");
            Check((await File.ReadAllBytesAsync(Path.Combine(root, legacy.RelativePath))).SequenceEqual(data), "Byte-array uploads must remain supported.");
            var largeData = Enumerable.Range(0, 150_000).Select(i => (byte)(i % 251)).ToArray();
            await using (var largeStream = new ShortReadStream(largeData, maxRead: 65_536))
            {
                var saved = await storage.SaveStreamAsync(new FileUploadRequest { FileName = "large.bin", MaxAllowedBytes = 200_000 }, largeStream);
                Check(saved.Length == 150_000 && saved.Sha256 == Convert.ToHexString(SHA256.HashData(largeData)).ToLowerInvariant(), "The configured global limit must allow its exact boundary and hash multiple chunks.");
                Check(largeStream.MaximumRequestedCount <= 65_536, "Storage reads must remain bounded to 64 KiB.");
            }
            count = CountFiles(root);
            await FailsAsync<InvalidOperationException>(() => storage.SaveStreamAsync(new FileUploadRequest { FileName = "large.bin", MaxAllowedBytes = 200_000 }, new ShortReadStream(new byte[150_001], maxRead: 65_536)));
            Check(CountFiles(root) == count, "Exceeding the global limit must remove the partial file.");

            var app = provider.GetRequiredService<FormsApplicationService>();
            await app.StoreFileStreamAsync(new FileUploadRequest { FileName = "allowed.txt" }, new ShortReadStream(data));
            await FailsAsync<UploadQuotaExceededException>(() => app.StoreFileStreamAsync(new FileUploadRequest { FileName = "limited.txt" }, new ShortReadStream(data)));
            await FailsAsync<UploadQuotaExceededException>(() => app.StoreFileAsync(new FileUploadInput { Request = new FileUploadRequest { FileName = "limited.txt", Content = data } }));
            using (var scope = provider.CreateScope())
            {
                var scopedGuard = scope.ServiceProvider.GetRequiredService<IAntiAbuseGuard>();
                Check(ReferenceEquals(scopedGuard, provider.GetRequiredService<IAntiAbuseGuard>()), "The quota must be shared between request scopes.");
                await FailsAsync<InvalidOperationException>(() => scopedGuard.CheckStreamingUploadAllowedAsync(new TestUserContext().GetCurrentUser(), request));
                await scopedGuard.CheckStreamingUploadAllowedAsync(new UserProfile { UserId = Guid.NewGuid(), Email = "other@example.test" }, request);
            }
            await TestConcurrentQuotaAsync();
            var unsupportedGuard = new LegacyGuard();
            await FailsAsync<NotSupportedException>(() => ((IAntiAbuseGuard)unsupportedGuard).CheckStreamingUploadAllowedAsync(new UserProfile(), request));
            var unsupportedStorage = new LegacyStorage();
            await FailsAsync<NotSupportedException>(() => ((IFileStorage)unsupportedStorage).SaveStreamAsync(request, new ShortReadStream(data)));
            Check(!unsupportedGuard.Called && !unsupportedStorage.Called, "Legacy implementations must fail closed instead of receiving empty upload content.");

            var disabledServices = new ServiceCollection();
            disabledServices.AddBlazorWebFormsCore();
            disabledServices.AddBlazorWebFormsSqlServer(options => { options.StorageRoot = root; options.EnableLocalFileStorage = false; });
            await using var disabledProvider = disabledServices.BuildServiceProvider();
            await FailsAsync<InvalidOperationException>(() => disabledProvider.GetRequiredService<IFileStorage>().SaveStreamAsync(request, new ShortReadStream(data)));
            Console.WriteLine("Upload streaming regressions passed.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task TestConcurrentQuotaAsync()
    {
        var services = new ServiceCollection();
        var clock = new TestClock();
        services.AddSingleton<TimeProvider>(clock);
        services.AddBlazorWebFormsSqlServer(options => { options.MaxUploadsPerMinute = 4; options.MaxNotificationsPerMinute = 1; });
        services.AddBlazorWebFormsCore();
        await using var provider = services.BuildServiceProvider();
        var guard = provider.GetRequiredService<IAntiAbuseGuard>();
        var user = new UserProfile { UserId = Guid.NewGuid(), Email = "concurrent@example.test" };
        var attempts = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            try
            {
                await guard.CheckStreamingUploadAllowedAsync(user, new FileUploadRequest());
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }));
        Check((await Task.WhenAll(attempts)).Count(allowed => allowed) == 4, "Concurrent uploads must enforce the configured quota exactly.");
        await guard.CheckOutboundNotificationAllowedAsync("email", "recipient@example.test");
        await FailsAsync<InvalidOperationException>(() => guard.CheckOutboundNotificationAllowedAsync("email", "recipient@example.test"));
        await guard.CheckOutboundNotificationAllowedAsync("email", "other@example.test");
        clock.UtcNow = clock.UtcNow.AddSeconds(59);
        await FailsAsync<UploadQuotaExceededException>(() => guard.CheckStreamingUploadAllowedAsync(user, new FileUploadRequest()));
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        await guard.CheckStreamingUploadAllowedAsync(user, new FileUploadRequest());
        await guard.CheckOutboundNotificationAllowedAsync("email", "recipient@example.test");
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static int CountFiles(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task FailsAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class ShortReadStream(byte[] data, bool failAfterFirstRead = false, CancellationTokenSource? cancelAfterFirstRead = null, int maxRead = 2) : Stream
    {
        private int position;
        public int MaximumRequestedCount { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (position > 0) cancelAfterFirstRead?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (position > 0 && failAfterFirstRead) throw new IOException("Simulated read failure.");
            MaximumRequestedCount = Math.Max(MaximumRequestedCount, count);
            if (position == data.Length) return Task.FromResult(0);
            var bytesRead = Math.Min(maxRead, Math.Min(count, data.Length - position));
            Array.Copy(data, position, buffer, offset, bytesRead);
            position += bytesRead;
            return Task.FromResult(bytesRead);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TestUserContext : ICurrentUserContext
    {
        public UserProfile GetCurrentUser() => new() { UserId = Guid.Empty, Email = "upload@example.test" };
    }

    private sealed class LegacyGuard : IAntiAbuseGuard
    {
        public bool Called { get; private set; }
        public Task CheckUploadAllowedAsync(UserProfile user, FileUploadRequest request, CancellationToken cancellationToken = default) { Called = true; return Task.CompletedTask; }
        public Task CheckOutboundNotificationAllowedAsync(string channel, string recipient, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private sealed class LegacyStorage : IFileStorage
    {
        public bool Called { get; private set; }
        public Task<StoredFile> SaveAsync(FileUploadRequest request, CancellationToken cancellationToken = default) { Called = true; throw new NotSupportedException(); }
        public Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
