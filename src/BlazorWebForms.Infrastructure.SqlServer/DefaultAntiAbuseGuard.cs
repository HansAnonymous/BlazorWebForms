using System.Collections.Concurrent;
using BlazorWebForms.Core.Abstractions;
using BlazorWebForms.Core.Models;

namespace BlazorWebForms.Infrastructure.SqlServer;

internal sealed class DefaultAntiAbuseGuard(BlazorWebFormsSqlServerOptions options, TimeProvider? timeProvider = null) : IAntiAbuseGuard
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> uploadEvents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> outboundEvents = new(StringComparer.OrdinalIgnoreCase);

    public Task CheckUploadAllowedAsync(UserProfile user, FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        if (options.MaxUploadsPerMinute <= 0)
        {
            return Task.CompletedTask;
        }

        var key = $"upload:{user.UserId}:{user.Email}";
        EnsureWithinRateLimit(uploadEvents, key, options.MaxUploadsPerMinute, TimeSpan.FromMinutes(1), static () => new UploadQuotaExceededException());
        return Task.CompletedTask;
    }

    public Task CheckStreamingUploadAllowedAsync(UserProfile user, FileUploadRequest request, CancellationToken cancellationToken = default) =>
        CheckUploadAllowedAsync(user, request, cancellationToken);

    public Task CheckOutboundNotificationAllowedAsync(string channel, string recipient, CancellationToken cancellationToken = default)
    {
        if (options.MaxNotificationsPerMinute <= 0)
        {
            return Task.CompletedTask;
        }

        var key = $"notify:{channel}:{recipient}";
        EnsureWithinRateLimit(outboundEvents, key, options.MaxNotificationsPerMinute, TimeSpan.FromMinutes(1), static () => new InvalidOperationException("Notification quota exceeded."));
        return Task.CompletedTask;
    }

    private void EnsureWithinRateLimit(
        ConcurrentDictionary<string, Queue<DateTimeOffset>> store,
        string key,
        int limit,
        TimeSpan window,
        Func<Exception> createException)
    {
        var queue = store.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            var now = clock.GetUtcNow();
            while (queue.Count > 0 && now - queue.Peek() >= window)
            {
                queue.Dequeue();
            }

            if (queue.Count >= limit)
            {
                throw createException();
            }

            queue.Enqueue(now);
        }
    }
}
