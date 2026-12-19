using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services.Optimization.Boot
{
    /// <summary>
    /// Deep boot scan: every source reads independently with a
    /// per-source timeout; a failed or slow source becomes an honest
    /// partial result, never an empty-looking complete list. Signature
    /// checks run bounded-parallel off the UI thread and are
    /// cancellable. No per-entry boot milliseconds are invented.
    /// </summary>
    public sealed class BootInspector
    {
        public static readonly TimeSpan DefaultSourceTimeout =
            TimeSpan.FromSeconds(30);

        private readonly IReadOnlyList<IBootSource> _sources;
        private readonly IPublisherVerifier _verifier;
        private readonly TimeSpan _sourceTimeout;

        public BootInspector(IReadOnlyList<IBootSource>? sources = null,
            IPublisherVerifier? verifier = null,
            TimeSpan? sourceTimeout = null)
        {
            if (sources == null)
            {
                var registry = new WindowsBootRegistryStore();
                sources = new IBootSource[]
                {
                    new RegistryBootSource(registry),
                    new StartupFolderBootSource(
                        new WindowsBootFolderStore(), registry),
                    new ScheduledTaskBootSource(
                        new ComScheduledTaskBootProvider()),
                    new AutoStartServiceBootSource(registry),
                    new ShellExtensionBootSource(registry)
                };
            }
            _sources = sources;
            _verifier = verifier ?? new AuthenticodePublisherVerifier();
            _sourceTimeout = sourceTimeout ?? DefaultSourceTimeout;
        }

        public async Task<BootScanResult> ScanAsync(
            CancellationToken ct = default)
        {
            var tasks = _sources.Select(source => ReadSourceAsync(source, ct))
                .ToList();
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var entries = results.SelectMany(r => r.Entries).ToList();
            var errors = results.SelectMany(r => r.Errors).ToList();

            entries = await EnrichAsync(entries, ct).ConfigureAwait(false);
            entries = entries
                .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(e => e.Source)
                .ThenBy(e => e.Scope)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new BootScanResult(entries, errors);
        }

        private async Task<BootScanResult> ReadSourceAsync(
            IBootSource source, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource
                .CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_sourceTimeout);
            try
            {
                var entries = await source.ReadAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
                return new BootScanResult(entries,
                    Array.Empty<BootSourceError>());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new BootScanResult(
                    Array.Empty<BootEntry>(),
                    new[]
                    {
                        new BootSourceError(source.Name,
                            "Source timed out after "
                            + _sourceTimeout.TotalSeconds + "s; results partial.")
                    });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new BootScanResult(
                    Array.Empty<BootEntry>(),
                    new[] { new BootSourceError(source.Name, ex.Message) });
            }
        }

        private async Task<List<BootEntry>> EnrichAsync(
            List<BootEntry> entries, CancellationToken ct)
        {
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = entries.Select(async entry =>
            {
                var enriched = entry;
                if (entry.Publisher.Status == BootSignatureStatus.NotChecked
                    && !string.IsNullOrWhiteSpace(entry.TargetPath)
                    && !entry.IsOrphan)
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var publisher = await Task.Run(
                            () => _verifier.Verify(entry.TargetPath!), ct)
                            .ConfigureAwait(false);
                        enriched = entry with { Publisher = publisher };
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                var (classification, reason) = BootClassifier.Classify(enriched);
                return enriched with
                {
                    Classification = classification,
                    ClassificationReason = reason
                };
            }).ToList();
            return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
        }
    }
}
