using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using LANCommander.Launcher.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LANCommander.Launcher.Tests.Tests;

/// <summary>
/// Avatars for chat notifications. However many messages from someone arrive at once, their picture is downloaded once
/// at a time: two downloads would write the same temporary file.
/// </summary>
public sealed class ChatAvatarCacheTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "LANCommander.Tests", Guid.NewGuid().ToString("N"));
    private readonly List<TaskCompletionSource<HttpResponseMessage>> _fetches = new();
    private readonly ChatAvatarCache _cache;

    public ChatAvatarCacheTests()
    {
        _cache = new ChatAvatarCache(null!, NullLogger<ChatAvatarCache>.Instance)
        {
            CacheDirectory = _directory,
            Fetch = _ =>
            {
                var fetch = new TaskCompletionSource<HttpResponseMessage>();

                lock (_fetches)
                    _fetches.Add(fetch);

                return fetch.Task;
            },
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Messages_arriving_together_download_the_avatar_once()
    {
        var first = _cache.GetPathAsync("alice");
        var second = _cache.GetPathAsync("Alice");

        Assert.Single(_fetches);

        _fetches[0].SetResult(Png());

        var path = await first;
        Assert.Equal(path, await second);
        Assert.Equal(Path.Combine(_directory, "alice.png"), path);
        Assert.True(File.Exists(path));

        // Kept for a while
        Assert.Equal(path, await _cache.GetPathAsync("alice"));
        Assert.Single(_fetches);
    }

    [Fact]
    public void A_finished_download_doesnt_forget_the_one_started_after_it()
    {
        // Each waiting caller resumes only when the test says, so the order below is the order things happen
        var context = new StepContext();
        Task<string?> Ask() => context.Run(() => _cache.GetPathAsync("alice"));

        var first = Ask();
        var second = Ask();

        // No avatar: nothing gets cached, so the next caller downloads again
        _fetches[0].SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        context.Step();
        Assert.Equal(2, context.Waiting);

        // One caller has its answer, and someone asks again before the other has had its own
        context.Step();
        Assert.True(first.IsCompleted ^ second.IsCompleted);
        var third = Ask();
        Assert.Equal(2, _fetches.Count);

        context.Step();
        Assert.True(first.IsCompleted && second.IsCompleted);

        // The third caller's download is still going, so a fourth waits on that rather than starting another
        var fourth = Ask();
        Assert.Equal(2, _fetches.Count);

        _fetches[1].SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        context.StepAll();
        Assert.True(third.IsCompletedSuccessfully && fourth.IsCompletedSuccessfully);
    }

    /// <summary>Holds back what awaits post until it is stepped through, one at a time</summary>
    private sealed class StepContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _posted = new();

        public int Waiting => _posted.Count;

        /// <summary>Calls <paramref name="ask"/> with this as the context, so what it awaits resumes through <see cref="Step"/></summary>
        public T Run<T>(Func<T> ask)
        {
            var previous = Current;
            SetSynchronizationContext(this);

            try
            {
                return ask();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));

        public void Step()
        {
            var (callback, state) = _posted.Dequeue();
            callback(state);
        }

        public void StepAll()
        {
            while (_posted.Count > 0)
                Step();
        }
    }

    private static HttpResponseMessage Png() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47])
        {
            Headers = { ContentType = new MediaTypeHeaderValue("image/png") },
        },
    };
}
