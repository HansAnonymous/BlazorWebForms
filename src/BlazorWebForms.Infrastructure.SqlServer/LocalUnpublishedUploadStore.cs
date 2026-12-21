using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Infrastructure.SqlServer;

internal sealed class LocalUnpublishedUploadStore(BlazorWebFormsSqlServerOptions options) : IUnpublishedUploadStore
{
    public async Task<StoredFile?> SaveIfCurrentAsync(
        IFileStorage storage, FileUploadRequest request, Stream content, Func<bool> isCurrent,
        CancellationToken cancellationToken = default)
    {
        var stored = await storage.SaveStreamAsync(request, content, cancellationToken);
        if (!options.EnableUnpublishedUploadReclamation || storage is not LocalFileStorage)
            return stored;

        // The metadata has not left this operation. A throwing callback retains the file.
        if (isCurrent()) return stored;
        await storage.DeleteAsync(stored.RelativePath, CancellationToken.None);
        return null;
    }
}
