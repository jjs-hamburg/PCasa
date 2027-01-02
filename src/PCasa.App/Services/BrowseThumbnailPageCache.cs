using PCasa.App.Data;
using System.Windows.Media.Imaging;
using PCasa.App.Models;

namespace PCasa.App.Services;

public sealed class BrowseThumbnailPageCache : IDisposable
{
    private const int PageSize = 32;
    private long MaximumDecodedBytes = 512L * 1024 * 1024;
    // During an index reflow, unchanged photos retain a small, bounded
    // bitmap bridge keyed by durable thumbnail identity. Their old page
    // numbers may have shifted because other photos were moved.
    private long MaximumRetainedBytes = 128L * 1024 * 1024;
    private static readonly int PageLoadConcurrency =
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    private readonly object _sync = new();
    private readonly PCasaScheduler? _scheduler;
    private readonly BrowseCacheRepository? _locations;
    public BrowseThumbnailPageCache(PCasaScheduler? scheduler = null,
        BrowseCacheRepository? locations = null)
    {
        _scheduler = scheduler;
        _locations = locations;
        _reader = new PackedThumbnailReader(locations);
    }
    internal void SetWorkspaceShare(int windowCount)
    {
        lock (_sync)
        {
            MaximumDecodedBytes = 512L * 1024 * 1024 / Math.Max(1,windowCount);
            MaximumRetainedBytes = 128L * 1024 * 1024 / Math.Max(1,windowCount);
            EvictIfNeeded(-1);
        }
    }

    private readonly PackedThumbnailReader _reader;
    private readonly SemaphoreSlim _pageLoadGate =
        new(PageLoadConcurrency, PageLoadConcurrency);
    private readonly Dictionary<int, PageState> _pages = new();
    private readonly LinkedList<int> _lru = new();
    // Pixel identity is independent from a photo's folder and file name.
    // A catalog relocation retains its image ID, tier and pack byte span.
    private readonly record struct ThumbnailContentKey(
        long ImageId, int Tier, string PackFile, long ByteOffset,
        int ByteLength, int PixelWidth, int PixelHeight,
        long ModifiedUtcTicks, string? LegacyThumbnailPath, long DeferredLocationSnapshot)
    {
        public static ThumbnailContentKey From(BrowseThumbnailIndexEntry item)
            => new(item.ImageId, item.Tier, item.PackFile, item.ByteOffset,
                item.ByteLength, item.PixelWidth, item.PixelHeight,
                item.ModifiedUtcTicks, item.LegacyThumbnailPath, item.DeferredLocationSnapshot);
    }

    private readonly Dictionary<ThumbnailContentKey, BitmapSource>
        _retainedBitmaps = new();
    private readonly Dictionary<ThumbnailContentKey, ThumbnailContentKey> _retainedAliases = new();
    // A small in-memory bridge displays the saved pixels immediately while
    // the packed cache is regenerated asynchronously; no disk sidecars.
    private readonly Dictionary<long, BitmapSource> _liveEditedThumbnails = new();
    private long _retainedBytes;

    private IReadOnlyList<BrowseThumbnailIndexEntry> _index =
        Array.Empty<BrowseThumbnailIndexEntry>();
    private long _decodedBytes;
    private HashSet<int> _visiblePages = new();
    private int _generation;
    private bool _disposed;

    public event EventHandler? PageReady;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _index.Count;
            }
        }
    }

    public void SetIndex(IReadOnlyList<BrowseThumbnailIndexEntry> index)
        =>SetIndex(index,knownDifferent:false);

    public void SetIndex(IReadOnlyList<BrowseThumbnailIndexEntry> index,bool knownDifferent)
    {
        ArgumentNullException.ThrowIfNull(index);

        lock (_sync)
        {
            ThrowIfDisposed();
            // The index describes image identity and packed byte locations.
            // Reapplying the same data must not discard already decoded pages.
            if (ReferenceEquals(_index, index) ||
                (!knownDifferent&&_index.Count == index.Count && _index.SequenceEqual(index)))
                return;
            _generation++;
            _visiblePages.Clear();

            // The old index may have shifted because a single picture moved.
            // Keep ONLY unchanged, already-decoded image identities available
            // until the new viewport pages are ready. This is a presentation
            // bridge, never a second catalog or alternative index. A changed
            // pack location/timestamp cannot accidentally reuse old pixels.
            // Keep previous retained pixels across several quick transfers:
            // a completed thumbnail page may not have loaded between two
            // commits. The bridge remains strictly bounded by its byte cap.
            // Keep complete pages at the same ordinal when every logical
            // thumbnail identity is unchanged. Metadata/face-only updates
            // must not evict already decoded images from unrelated pages.
            _retainedAliases.Clear();
            foreach (var page in _pages.Values.ToArray())
            {
                var startIndex=page.PageNumber*PageSize;
                var count=Math.Min(PageSize,index.Count-startIndex);
                bool unchanged=page.Bitmaps is { } existing&&count==existing.Length&&count>0;
                if(unchanged)
                    for(int i=0;i<count;i++)
                        if(ThumbnailContentKey.From(_index[startIndex+i])!=ThumbnailContentKey.From(index[startIndex+i]))
                        {unchanged=false;break;}
                if(unchanged)continue;
                if (page.Bitmaps is { } decoded)
                {
                    var start = page.PageNumber * PageSize;
                    for (var offset = 0; offset < decoded.Length &&
                         start + offset < _index.Count; offset++)
                    {
                        var bitmap = decoded[offset];
                        if (bitmap is null) continue;
                        var bytes = (long)bitmap.PixelWidth *
                            Math.Max(1, bitmap.PixelHeight) * 4L;
                        if (bytes > MaximumRetainedBytes ||
                            bytes + _retainedBytes > MaximumRetainedBytes)
                            continue;
                        var logical = ThumbnailContentKey.From(_index[start + offset]);
                        var actual = page.ContentKeys?[offset] ?? logical;
                        if (_retainedBitmaps.TryAdd(actual, bitmap))
                            _retainedBytes += bytes;
                        _retainedAliases[logical] = actual;
                    }
                }
                page.Cancellation.Cancel();
                page.Cancellation.Dispose();
                if(page.LruNode is not null)_lru.Remove(page.LruNode);
                _decodedBytes-=page.EstimatedBytes;
                _pages.Remove(page.PageNumber);
            }
            _index = index;
        }
    }

    // The pixel revision is unchanged. Adopt the new metadata projection
    // without changing generation, canceling pages or dropping live previews.
    public void ApplyDerivationProjection(
        IReadOnlyList<BrowseThumbnailIndexEntry> before,IReadOnlyList<BrowseThumbnailIndexEntry> after,
        IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> replacements)
    {
        lock(_sync)
        {
            if(_disposed)return;
            _index=ThumbnailRefreshProjection.RebaseDerivations(_index,before,after,replacements);
        }
    }

    // A disk restore invalidates both the packed-cache entry AND every
    // already decoded/live-edited pixel that might still show the pre-restore
    // picture. Cancel pending page reads so stale results cannot reappear.
    // Restores are manual and infrequent; dropping decoded pages here costs
    // less than displaying the wrong photograph across multiple gallery tiers.
    public void InvalidateImage(long imageId)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _generation++;
            foreach (var page in _pages.Values)
            {
                page.Cancellation.Cancel();
                page.Cancellation.Dispose();
            }
            _pages.Clear();
            _lru.Clear();
            _decodedBytes = 0;
            _retainedBitmaps.Clear();
            _retainedAliases.Clear();
            _retainedBytes = 0;
            _liveEditedThumbnails.Remove(imageId);
        }
        PageReady?.Invoke(this, EventArgs.Empty);
    }

    // Change only the requested thumbnails. Their packed byte locations
    // change during an explicit rebuild, but all other cached pages, their
    // outstanding readers, the gallery ordering and scroll stay untouched.
    // Fresh bitmaps were decoded off the dispatcher by the P0 operation.
    public void ReplaceThumbnailEntries(
        IReadOnlyDictionary<long, BrowseThumbnailIndexEntry> updatedEntries,
        IReadOnlyDictionary<long, BitmapSource> decodedImages)
    {
        ArgumentNullException.ThrowIfNull(updatedEntries);
        ArgumentNullException.ThrowIfNull(decodedImages);
        if (updatedEntries.Count == 0) return;

        lock (_sync)
        {
            if (_disposed || _index.Count == 0) return;
            BrowseThumbnailIndexEntry[]? patched = null;
            var reloadPages = new HashSet<int>();
            // A manual rebuild may preserve the source timestamp. Invalidate
            // every retained physical key for these IDs, not just the old
            // compact row's unresolved identity.
            foreach (var key in _retainedBitmaps.Keys.Where(key => updatedEntries.ContainsKey(key.ImageId)).ToArray())
                ReleaseRetained(key);
            foreach (var key in _retainedAliases.Keys.Where(key => updatedEntries.ContainsKey(key.ImageId)).ToArray())
                _retainedAliases.Remove(key);
            for (var i = 0; i < _index.Count; i++)
            {
                var original = _index[i];
                if (!updatedEntries.TryGetValue(original.ImageId, out var renewed))
                    continue;
                var newer = ThumbnailRefreshProjection.ReplaceLocation(original, renewed);
                patched ??= _index.ToArray();
                patched[i] = newer;
                _liveEditedThumbnails.Remove(original.ImageId);
                var pageNumber = i / PageSize;
                if (!_pages.TryGetValue(pageNumber, out var page)) continue;

                if (page.Bitmaps is { } bitmaps &&
                    decodedImages.TryGetValue(original.ImageId, out var bitmap))
                {
                    var offset = i % PageSize;
                    var previous = bitmaps[offset];
                    bitmaps[offset] = bitmap;
                    if (page.ContentKeys is { } keys) keys[offset] = ThumbnailContentKey.From(newer);
                    var previousBytes = previous is null ? 0L :
                        (long)previous.PixelWidth * Math.Max(1, previous.PixelHeight) * 4;
                    var currentBytes = (long)bitmap.PixelWidth *
                        Math.Max(1, bitmap.PixelHeight) * 4;
                    var delta = currentBytes - previousBytes;
                    page.EstimatedBytes += delta;
                    _decodedBytes += delta;
                }
                else
                {
                    // An in-flight page captured the OLD index and must not
                    // publish stale pixels. Only that page is retried.
                    page.Cancellation.Cancel();
                    if (page.LruNode is not null) _lru.Remove(page.LruNode);
                    _decodedBytes -= page.EstimatedBytes;
                    _pages.Remove(pageNumber);
                    page.Cancellation.Dispose();
                    reloadPages.Add(pageNumber);
                }
            }
            if (patched is null) return;
            _index = patched;
            foreach (var pageNumber in reloadPages)
                _ = RequestPageLocked(pageNumber);
            EvictIfNeeded(-1);
        }
        PageReady?.Invoke(this, EventArgs.Empty);
    }

    public void ShowEditedImage(long imageId, BitmapSource source)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0) return;
        var scale = Math.Min(1.0, 512.0 /
            Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource reduced = scale < 1
            ? new System.Windows.Media.Imaging.TransformedBitmap(source,
                new System.Windows.Media.ScaleTransform(scale, scale))
            : source;
        if (reduced.CanFreeze) reduced.Freeze();
        lock (_sync)
        {
            if (_disposed) return;
            if (_liveEditedThumbnails.Count >= 64)
                _liveEditedThumbnails.Remove(_liveEditedThumbnails.Keys.First());
            _liveEditedThumbnails[imageId] = reduced;
        }
        PageReady?.Invoke(this, EventArgs.Empty);
    }

    // The caller has verified identical original content hashes. Reuse an
    // already decoded, revision-qualified bitmap only; never use the live
    // edited preview, which may represent different pixels.
    public void ReuseVerifiedCopyPreview(long sourceId,long copyId)
    {
        bool ready=false;
        lock(_sync)
        {
            if(_disposed||sourceId==copyId||_liveEditedThumbnails.ContainsKey(sourceId))return;
            int source=-1,copy=-1;
            for(int i=0;i<_index.Count&&(source<0||copy<0);i++)
            {
                if(_index[i].ImageId==sourceId)source=i;
                if(_index[i].ImageId==copyId)copy=i;
            }
            if(source<0||copy<0||_index[source].Tier!=_index[copy].Tier||
                _index[source].PixelWidth!=_index[copy].PixelWidth||
                _index[source].PixelHeight!=_index[copy].PixelHeight||
                !TryGet(source,out var bitmap)||bitmap is null)return;
            var key=ThumbnailContentKey.From(_index[copy]);
            long bytes=(long)bitmap.PixelWidth*Math.Max(1,bitmap.PixelHeight)*4L;
            if(bytes<=MaximumRetainedBytes-_retainedBytes&&_retainedBitmaps.TryAdd(key,bitmap))
            {
                _retainedBytes+=bytes;
                ready=true;
            }
        }
        if(ready)PageReady?.Invoke(this,EventArgs.Empty);
    }

    public static bool SameThumbnailContent(BrowseThumbnailIndexEntry first,
        BrowseThumbnailIndexEntry second)
        => ThumbnailContentKey.From(first) == ThumbnailContentKey.From(second);

    // Non-gallery consumers have catalog entries, not display-index ordinals.
    // Search only resident pages and the bounded retained cache.
    public bool TryGetByIdentity(BrowseThumbnailIndexEntry expected, out BitmapSource? bitmap)
    {
        lock (_sync)
        {
            bitmap = null;
            if (_disposed) return false;
            var key = ThumbnailContentKey.From(expected);
            if (_retainedBitmaps.TryGetValue(_retainedAliases.GetValueOrDefault(key, key), out bitmap))
                return true;
            foreach (var (number, page) in _pages)
            {
                if (page.Bitmaps is not { } pixels) continue;
                var start = number * PageSize;
                for (int offset = 0; offset < pixels.Length && start + offset < _index.Count; offset++)
                    if (ThumbnailContentKey.From(_index[start + offset]) == key)
                        return TryGet(start + offset, out bitmap);
            }
            return false;
        }
    }

    public bool TryGet(int imageIndex, out BitmapSource? bitmap)
    {
        lock (_sync)
        {
            if (_disposed || imageIndex < 0 || imageIndex >= _index.Count)
            {
                bitmap = null;
                return false;
            }

            if (_liveEditedThumbnails.TryGetValue(
                    _index[imageIndex].ImageId, out bitmap))
                return true;
            var pageNumber = imageIndex / PageSize;
            if (_pages.TryGetValue(pageNumber, out var page) &&
                page.Bitmaps is { } bitmaps)
            {
                TouchLoadedPage(page);
                bitmap = bitmaps[imageIndex - (pageNumber * PageSize)];
                if (bitmap is not null) return true;
            }
            // A changed index may renumber every page after a moved image.
            // Reuse unchanged decoded pictures by their full cache entry,
            // not by their old ordinal (which would display wrong photos).
            var logical = ThumbnailContentKey.From(_index[imageIndex]);
            var retainedKey = _retainedAliases.GetValueOrDefault(logical, logical);
            if (_retainedBitmaps.TryGetValue(retainedKey, out bitmap))
                return true;
            bitmap = null;
            return false;
        }
    }

    public void UpdateViewport(
        int firstVisibleIndex, int lastVisibleIndex, int scrollDirection)
        => UpdateViewportRanges(
            new[] { (First: firstVisibleIndex, Last: lastVisibleIndex) },
            scrollDirection);

    public void UpdateViewportRanges(
        IReadOnlyList<(int First, int Last)> visibleRanges, int scrollDirection)
    {
        ArgumentNullException.ThrowIfNull(visibleRanges);
        List<int> visiblePages;
        List<int> prefetchPages;
        HashSet<int> desiredPages;

        lock (_sync)
        {
            if (_disposed || _index.Count == 0 || visibleRanges.Count == 0)
                return;

            var pageNumbers = new SortedSet<int>();
            foreach (var (first, last) in visibleRanges)
            {
                if (first < 0 || last < first || first >= _index.Count)
                    continue;
                var firstPage = first / PageSize;
                var lastPage = Math.Min(last, _index.Count - 1) / PageSize;
                for (var page = firstPage; page <= lastPage; page++)
                    pageNumbers.Add(page);
            }
            if (pageNumbers.Count == 0) return;

            visiblePages = pageNumbers.ToList();
            _visiblePages = pageNumbers.ToHashSet();
            var maximumPage = (_index.Count - 1) / PageSize;
            // At least the previous six pages, up to one more visible
            // screen of pages on dense/wide galleries. Cache remains bounded.
            var forward = Math.Clamp(visiblePages.Count, 6, 12);
            var behind = scrollDirection >= 0 ? 2 : forward;
            var ahead = scrollDirection >= 0 ? forward : 2;
            prefetchPages = new List<int>();

            for (var page = Math.Max(0, pageNumbers.Min - behind);
                 page < pageNumbers.Min; page++)
                prefetchPages.Add(page);
            for (var page = pageNumbers.Max + 1;
                 page <= Math.Min(maximumPage, pageNumbers.Max + ahead); page++)
                prefetchPages.Add(page);

            desiredPages = visiblePages.Concat(prefetchPages).ToHashSet();
            foreach (var state in _pages.Values.ToArray())
            {
                if (state.Bitmaps is null && !desiredPages.Contains(state.PageNumber))
                    state.Cancellation.Cancel();
            }
        }

        // Schedule visible pages before speculative prefetch pages. A collapsed
        // interval between visible sections is never iterated over.
        foreach (var page in scrollDirection >= 0
                     ? visiblePages : visiblePages.AsEnumerable().Reverse())
            RequestPage(page);

        // Nearest forward pages first; only then warm the reverse direction.
        foreach (var page in prefetchPages.OrderBy(page =>
                     scrollDirection >= 0 ? (page > visiblePages[^1] ? 0 : 1)
                                          : (page < visiblePages[0] ? 0 : 1))
                 .ThenBy(page => page < visiblePages[0] ? visiblePages[0] - page : page - visiblePages[^1]))
            RequestPage(page);
    }

    public Task WarmRangeAsync(
        int firstIndex, int lastIndex, CancellationToken cancellationToken = default)
        => WarmRangesAsync(new[] { (First: firstIndex, Last: lastIndex) }, cancellationToken);

    public async Task WarmRangesAsync(
        IReadOnlyList<(int First, int Last)> ranges,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        IReadOnlyList<Task> tasks;
        lock (_sync)
        {
            if (_disposed || _index.Count == 0 || ranges.Count == 0)
                return;

            var pages = new SortedSet<int>();
            foreach (var (first, last) in ranges)
            {
                if (first < 0 || last < first || first >= _index.Count)
                    continue;
                for (var page = first / PageSize;
                     page <= Math.Min(last, _index.Count - 1) / PageSize; page++)
                    pages.Add(page);
            }
            tasks = pages.Select(RequestPageLocked).ToArray();
        }

        await Task.WhenAll(tasks).WaitAsync(cancellationToken);
    }

    private void RequestPage(int pageNumber)
    {
        lock (_sync)
        {
            if (_disposed || pageNumber < 0)
            {
                return;
            }

            _ = RequestPageLocked(pageNumber);
        }
    }

    private Task RequestPageLocked(int pageNumber)
    {
        var maximumPage = _index.Count == 0 ? -1 : (_index.Count - 1) / PageSize;
        if (pageNumber > maximumPage)
        {
            return Task.CompletedTask;
        }

        if (_pages.TryGetValue(pageNumber, out var canceled) &&
            canceled.Bitmaps is null && canceled.Token.IsCancellationRequested && _scheduler is null)
        {
            // A quick reversal can revisit a canceled prefetch before its
            // worker unwinds. Its old identity must not block a fresh page.
            _pages.Remove(pageNumber);
            canceled.Cancellation.Dispose();
        }
        if (_pages.TryGetValue(pageNumber, out var existing))
        {
            if (existing.Bitmaps is not null)
            {
                TouchLoadedPage(existing);
            }

            return existing.LoadTask ?? Task.CompletedTask;
        }

        var cancellation = new CancellationTokenSource();
        var state = new PageState(pageNumber, cancellation);
        _pages.Add(pageNumber, state);

        var generation = _generation;
        var index = _index;
        state.LoadTask = _scheduler is null
            ? Task.Run(() => LoadPageAsync(state, index, generation), CancellationToken.None)
            : LoadScheduledPageAsync(state, index, generation);
        return state.LoadTask;
    }

    private async Task LoadScheduledPageAsync(
        PageState state, IReadOnlyList<BrowseThumbnailIndexEntry> index, int generation)
    {
        try
        {
            await _scheduler!.EnqueueAsync(
                $"thumbnail-page:{generation}:{state.PageNumber}",
                SchedulerPriority.UserAction,
                _ => LoadPageAsync(state, index, generation),
                cancellationToken: state.Token,
                workKind: SchedulerWorkKind.ThumbnailRead);
        }
        catch (OperationCanceledException) { /* Viewport or index changed. */ }
        catch (ObjectDisposedException) { /* Window is closing. */ }
        finally
        {
            // A scheduler job can be canceled BEFORE LoadPageAsync ever ran.
            // In that case its own cancellation handler never removes the
            // placeholder. Without this cleanup a later revisit sees a
            // completed LoadTask and permanently skips the missing page.
            lock (_sync)
            {
                if (!_disposed && state.Token.IsCancellationRequested &&
                    state.Bitmaps is null &&
                    _pages.TryGetValue(state.PageNumber, out var current) &&
                    ReferenceEquals(current, state))
                {
                    _pages.Remove(state.PageNumber);
                    state.Cancellation.Dispose();
                }
            }
        }
    }

    private async Task LoadPageAsync(
        PageState state,
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        int generation)
    {
        var entered = false;
        try
        {
            await _pageLoadGate.WaitAsync(state.Token);
            entered = true;

            var start = state.PageNumber * PageSize;
            var count = Math.Min(PageSize, index.Count - start);
            if (count <= 0)
            {
                return;
            }

            var pageEntries = new BrowseThumbnailIndexEntry[count];
            for (var offset = 0; offset < count; offset++)
                pageEntries[offset] = index[start + offset];
            IReadOnlyDictionary<long, BrowseThumbnailIndexEntry>? locations = null;
            if (pageEntries.Any(entry => entry.DeferredLocationSnapshot != 0))
            {
                if (_locations is null)
                    throw new InvalidOperationException("Deferred gallery page has no location repository.");
                locations = _locations.ResolveThumbnailLocations(pageEntries, state.Token);
            }
            var bitmaps = new BitmapSource?[count];
            var contentKeys = new ThumbnailContentKey?[count];
            long estimatedBytes = 0;

            for (var offset = 0; offset < count; offset++)
            {
                state.Token.ThrowIfCancellationRequested();
                try
                {
                    var entry = pageEntries[offset];
                    if (locations is not null && !locations.TryGetValue(entry.ImageId, out entry))
                        continue;
                    // Packed spans are immutable. Reuse pixels only AFTER a
                    // batched lookup confirms the same physical byte span.
                    // Unpacked legacy paths are not immutable; retain their
                    // snapshot identity instead of trusting a filename alone.
                    var key = entry.ByteLength > 0 && !string.IsNullOrWhiteSpace(entry.PackFile)
                        ? ThumbnailContentKey.From(entry)
                        : ThumbnailContentKey.From(pageEntries[offset]);
                    contentKeys[offset] = key;
                    BitmapSource? bitmap;
                    lock (_sync) _retainedBitmaps.TryGetValue(key, out bitmap);
                    bitmap ??= _reader.Load(entry, state.Token);
                    bitmaps[offset] = bitmap;
                    if (bitmap is not null)
                    {
                        estimatedBytes += Math.Max(
                            1L,
                            (long)bitmap.PixelWidth * Math.Max(1, bitmap.PixelHeight) * 4L);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // One damaged cache entry must not prevent the rest of the page
                    // from becoming usable. A later cache rebuild can repair it.
                }
            }

            var publish = false;
            lock (_sync)
            {
                if (!_disposed &&
                    generation == _generation &&
                    !state.Token.IsCancellationRequested &&
                    _pages.TryGetValue(state.PageNumber, out var current) &&
                    ReferenceEquals(current, state))
                {
                    state.Bitmaps = bitmaps;
                    state.ContentKeys = contentKeys;
                    state.EstimatedBytes = estimatedBytes;
                    _decodedBytes += estimatedBytes;
                    TouchLoadedPage(state);
                    // A full fresh page supersedes its identical retained
                    // entries. Release their extra lifetime before eviction.
                    for (var offset = 0; offset < count; offset++)
                    {
                        if (contentKeys[offset] is { } key && bitmaps[offset] is not null)
                            ReleaseRetained(key);
                        _retainedAliases.Remove(ThumbnailContentKey.From(pageEntries[offset]));
                    }
                    EvictIfNeeded(state.PageNumber);
                    publish = true;
                }
            }

            if (publish)
            {
                PageReady?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (_pages.TryGetValue(state.PageNumber, out var current) &&
                    ReferenceEquals(current, state) &&
                    state.Bitmaps is null)
                {
                    _pages.Remove(state.PageNumber);
                    state.Cancellation.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Gallery.PageLocationRead", ex);
            lock (_sync)
            {
                if (_pages.TryGetValue(state.PageNumber, out var current) &&
                    ReferenceEquals(current, state) && state.Bitmaps is null)
                {
                    _pages.Remove(state.PageNumber);
                    state.Cancellation.Dispose();
                }
            }
        }
        finally
        {
            if (entered)
            {
                _pageLoadGate.Release();
            }
        }
    }

    private void ReleaseRetained(ThumbnailContentKey key)
    {
        if (_retainedBitmaps.Remove(key, out var bitmap))
            _retainedBytes -= (long)bitmap.PixelWidth * Math.Max(1, bitmap.PixelHeight) * 4L;
    }

    private void TouchLoadedPage(PageState page)
    {
        // Rendering can touch the same page dozens of times in a frame.
        // Reuse its linked-list node; do not allocate on every thumbnail.
        if (ReferenceEquals(page.LruNode, _lru.First) && page.LruNode is not null) return;
        if (page.LruNode is { } node)
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
        else page.LruNode = _lru.AddFirst(page.PageNumber);
    }

    private void EvictIfNeeded(int protectedPage)
    {
        if (_decodedBytes + _retainedBytes > MaximumDecodedBytes)
        {
            // Favor the newly visible page over an old-index preview bridge.
            // Keep newly saved image pixels until the fresh packed cache is ready.
            _retainedBitmaps.Clear();
            _retainedAliases.Clear();
            _retainedBytes = 0;
        }
        while (_decodedBytes > MaximumDecodedBytes && _lru.Last is { } last)
        {
            // Speculative loads must not displace currently visible pages
            // while any non-visible page (including the speculative one) exists.
            LinkedListNode<int>? candidate = last;
            while (candidate is not null && _visiblePages.Contains(candidate.Value))
                candidate = candidate.Previous;
            last = candidate ?? last;
            var pageNumber = last.Value;
            if (pageNumber == protectedPage && _lru.Count == 1)
            {
                break;
            }

            _lru.Remove(last);
            if (!_pages.TryGetValue(pageNumber, out var page) || page.Bitmaps is null)
            {
                continue;
            }

            _decodedBytes -= page.EstimatedBytes;
            page.Bitmaps = null;
            page.EstimatedBytes = 0;
            page.LruNode = null;
            page.Cancellation.Dispose();
            _pages.Remove(pageNumber);
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var page in _pages.Values)
            {
                page.Cancellation.Cancel();
                page.Cancellation.Dispose();
            }

            _pages.Clear();
            _lru.Clear();
            _decodedBytes = 0;
            _retainedBitmaps.Clear();
            _retainedAliases.Clear();
            _liveEditedThumbnails.Clear();
            _retainedBytes = 0;
            _index = Array.Empty<BrowseThumbnailIndexEntry>();
        }

        // Do not dispose the semaphore/pack reader here while cancelled workers may
        // still be unwinding. The main window is closing and the process owns these
        // short-lived resources; avoiding a disposal race is more important.
    }

    private sealed class PageState
    {
        public PageState(int pageNumber, CancellationTokenSource cancellation)
        {
            PageNumber = pageNumber;
            Cancellation = cancellation;
            Token = cancellation.Token;
        }

        public int PageNumber { get; }
        public CancellationTokenSource Cancellation { get; }
        public CancellationToken Token { get; }
        public Task? LoadTask { get; set; }
        public BitmapSource?[]? Bitmaps { get; set; }
        public ThumbnailContentKey?[]? ContentKeys { get; set; }
        public long EstimatedBytes { get; set; }
        public LinkedListNode<int>? LruNode { get; set; }
    }
}
