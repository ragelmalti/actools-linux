using System;
using System.Threading;
using System.Threading.Tasks;

namespace AcManager.Tools.Platform {
    /// <summary>
    /// Keeps adding many archives at once from using up all memory: each 7-Zip needs up to a few hundred MB, so only two
    /// archives are scanned at a time, and they are unpacked one by one. One instance per installation entry; nothing is
    /// held while an entry waits for the user (password, what to install).
    /// </summary>
    internal sealed class InstallationQueue : IDisposable {
        private static readonly SemaphoreSlim Scans = new SemaphoreSlim(2, 2);
        private static readonly SemaphoreSlim Installs = new SemaphoreSlim(1, 1);

        private SemaphoreSlim _held;

        public Task WaitToScanAsync(Action onWaiting, CancellationToken cancellation) => EnterAsync(Scans, onWaiting, cancellation);

        public Task WaitToInstallAsync(Action onWaiting, CancellationToken cancellation) => EnterAsync(Installs, onWaiting, cancellation);

        private async Task EnterAsync(SemaphoreSlim queue, Action onWaiting, CancellationToken cancellation) {
            Release();
            if (!queue.Wait(0)) {
                onWaiting?.Invoke();
                await queue.WaitAsync(cancellation);
            }
            _held = queue;
        }

        public void Release() => Interlocked.Exchange(ref _held, null)?.Release();

        public void Dispose() => Release();
    }
}
