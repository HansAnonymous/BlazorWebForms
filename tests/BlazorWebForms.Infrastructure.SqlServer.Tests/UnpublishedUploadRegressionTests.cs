using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;
using BlazorWebForms.Core.Services;
using BlazorWebForms.Infrastructure.SqlServer;
using Microsoft.Extensions.DependencyInjection;

internal static class UnpublishedUploadRegressionTests
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Environment.CurrentDirectory, ".selector-check", $"unpublished-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var provider = CreateProvider(root, enabled: true);
            var app = provider.GetRequiredService<FormsApplicationService>();
            var request = new FileUploadRequest { FileName = "test.txt" };
            var bytes = new byte[] { 1, 2, 3, 4 };

            var accepted = await app.StoreFileStreamIfCurrentAsync(request, new MemoryStream(bytes), () => true);
            Check(accepted is not null && File.Exists(Path.Combine(root, accepted.RelativePath)), "Accepted metadata must reference an intact file.");
            var acceptedPath = accepted!.RelativePath;

            var gate = new GatedStream(bytes);
            var current = true;
            var pending = app.StoreFileStreamIfCurrentAsync(request, gate, () => current);
            await gate.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(15));
            current = false;
            gate.Resume.TrySetResult();
            var rejected = await pending;
            Check(rejected is null, "Superseded upload must not expose metadata.");
            Check(CountFiles(root) == 1, "Only the superseded new file should be removed.");
            Check((await File.ReadAllBytesAsync(Path.Combine(root, acceptedPath))).SequenceEqual(bytes), "Previously exposed file must remain intact.");

            using var cancellation = new CancellationTokenSource();
            var cancelled = await app.StoreFileStreamIfCurrentAsync(request, new MemoryStream(bytes), () =>
            {
                cancellation.Cancel();
                return !cancellation.IsCancellationRequested;
            }, cancellation.Token);
            Check(cancelled is null && CountFiles(root) == 1, "Cancellation at completion must reclaim only the unpublished file, despite the cancelled token.");

            using var laterCancellation = new CancellationTokenSource();
            var exposed = await app.StoreFileStreamIfCurrentAsync(request, new MemoryStream(bytes), () => true, laterCancellation.Token);
            Check(exposed is not null, "A current upload must expose metadata.");
            laterCancellation.Cancel();
            Check(File.Exists(Path.Combine(root, exposed!.RelativePath)), "Subsequent cancellation must not delete an exposed upload.");

            var beforeFailure = CountFiles(root);
            try
            {
                await app.StoreFileStreamIfCurrentAsync(request, new MemoryStream(bytes), () => throw new InvalidOperationException("callback failed"));
                throw new Exception("A throwing callback must propagate.");
            }
            catch (InvalidOperationException ex) when (ex.Message == "callback failed") { }
            Check(CountFiles(root) == beforeFailure + 1, "A throwing callback must retain the upload.");
            var normal = await app.StoreFileStreamAsync(request, new MemoryStream(bytes));
            Check(File.Exists(Path.Combine(root, normal.RelativePath)), "The ordinary streaming API must remain unaffected.");

            await using var disabled = CreateProvider(root, enabled: false);
            var retained = await disabled.GetRequiredService<FormsApplicationService>().StoreFileStreamIfCurrentAsync(request, new MemoryStream(bytes), () => false);
            Check(retained is not null && File.Exists(Path.Combine(root, retained.RelativePath)), "Default-disabled reclamation must retain uploads.");

            var shared = new SharedStorage(acceptedPath);
            await using var custom = CreateProvider(root, enabled: true, shared);
            var callbackCalled = false;
            var customResult = await custom.GetRequiredService<FormsApplicationService>().StoreFileStreamIfCurrentAsync(request, new MemoryStream(bytes), () => { callbackCalled = true; return false; });
            Check(customResult?.RelativePath == acceptedPath && !callbackCalled && !shared.Deleted, "Custom storage must never enter local reclamation.");
            Check(File.Exists(Path.Combine(root, acceptedPath)), "A custom provider's shared file must remain intact.");
            Console.WriteLine("Unpublished upload reclamation regressions passed.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static ServiceProvider CreateProvider(string root, bool enabled, IFileStorage? custom = null)
    {
        var services = new ServiceCollection();
        if (custom is not null) services.AddSingleton(custom);
        services.AddBlazorWebFormsSqlServer(options =>
        {
            options.StorageRoot = root;
            options.EnableUnpublishedUploadReclamation = enabled;
        });
        services.AddBlazorWebFormsCore();
        return services.BuildServiceProvider();
    }

    private static int CountFiles(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private sealed class SharedStorage(string path) : IFileStorage
    {
        public bool Deleted { get; private set; }
        public Task<StoredFile> SaveAsync(FileUploadRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StoredFile> SaveStreamAsync(FileUploadRequest request, Stream content, CancellationToken cancellationToken = default) => Task.FromResult(new StoredFile { RelativePath = path, Length = 4 });
        public Task<Stream> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default) { Deleted = true; return Task.CompletedTask; }
    }

    private sealed class GatedStream(byte[] data) : Stream
    {
        private bool sent;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (!sent)
            {
                sent = true;
                Array.Copy(data, 0, buffer, offset, data.Length);
                return data.Length;
            }
            Waiting.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return 0;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
