using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LANCommander.SDK.Services
{
    /// <summary>
    /// The runs of each game under way, one cancellation token per run. A game can be run more than once at a time
    /// (the game and one of its tools, say), so a run only ever removes itself: one finishing mustn't make the other
    /// look stopped, or take its token with it. Read from the UI thread while runs start and end elsewhere, so locked.
    /// </summary>
    internal sealed class RunningGames
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, List<CancellationTokenSource>> _runs = new();

        /// <summary>Records a new run of the game and returns the token that stops it.</summary>
        public CancellationTokenSource Start(Guid gameId)
        {
            var run = new CancellationTokenSource();

            lock (_gate)
            {
                if (!_runs.TryGetValue(gameId, out var runs))
                    _runs[gameId] = runs = new List<CancellationTokenSource>();

                runs.Add(run);
            }

            return run;
        }

        /// <summary>Forgets this run. Returns false when it had already ended.</summary>
        public bool End(Guid gameId, CancellationTokenSource run)
        {
            lock (_gate)
            {
                if (!_runs.TryGetValue(gameId, out var runs) || !runs.Remove(run))
                    return false;

                if (runs.Count == 0)
                    _runs.Remove(gameId);

                return true;
            }
        }

        /// <summary>Whether any run of the game is going and hasn't been told to stop.</summary>
        public bool IsRunning(Guid gameId)
        {
            lock (_gate)
                return _runs.TryGetValue(gameId, out var runs) && runs.Any(r => !r.IsCancellationRequested);
        }

        /// <summary>Tells every run of the game to stop. Each leaves on its own as it winds down.</summary>
        public async Task StopAsync(Guid gameId)
        {
            CancellationTokenSource[] runs;

            lock (_gate)
                runs = _runs.TryGetValue(gameId, out var current) ? current.ToArray() : Array.Empty<CancellationTokenSource>();

            foreach (var run in runs)
            {
                try
                {
                    await run.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    // It ended between being looked up and being stopped
                }
            }
        }
    }
}
