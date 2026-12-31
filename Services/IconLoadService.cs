using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace SpeedExplorer;

internal sealed class IconLoadService : IDisposable
{
    private readonly Control _ui;
    private ImageList _smallIcons;
    private ImageList _largeIcons;
    private readonly Action _requestRepaint;
    private readonly Action<string>? _iconApplied;
    private readonly Func<bool>? _shouldLoadLargeIcons;
    private readonly Func<IDisposable?>? _beginImageListDetach;

    private readonly Dictionary<string, long> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _prioritizedPending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<IconLoadRequest> _visibleHighQueue = new();
    private readonly ConcurrentQueue<IconLoadRequest> _highQueue = new();
    private readonly ConcurrentQueue<IconLoadRequest> _visibleQueue = new();
    private readonly ConcurrentQueue<IconLoadRequest> _lowQueue = new();
    private readonly ConcurrentQueue<ReadyIcon> _ready = new();
    private readonly ConcurrentDictionary<string, long> _thumbnailRetryAfter = new(StringComparer.OrdinalIgnoreCase);
    private readonly AutoResetEvent _signal = new(false);

    private volatile bool _stop;
    private volatile bool _suspendLowPriority;
    private int _generation;
    private long _nextRequestId;
    private long _activeRequestId;
    private int _flushScheduled;
    private Thread? _worker;

    private const int UniqueImageRetryDelayMs = 1500;

    private struct IconLoadRequest
    {
        public int Generation;
        public long RequestId;
        public string KeyOrPath;
        public string? LookupPath;
        public bool IsDirectory;
        public bool Colored;
        public bool LowPriority;
        public bool ForceReload;
    }

    private struct ReadyIcon
    {
        public int Generation;
        public string KeyOrPath;
        public Bitmap? SmallIcon;
        public Bitmap? LargeIcon;
        public bool ForceReload;
    }

    public IconLoadService(
        Control ui,
        ImageList smallIcons,
        ImageList largeIcons,
        Action requestRepaint,
        Action<string>? iconApplied = null,
        Func<bool>? shouldLoadLargeIcons = null,
        Func<IDisposable?>? beginImageListDetach = null)
    {
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _smallIcons = smallIcons ?? throw new ArgumentNullException(nameof(smallIcons));
        _largeIcons = largeIcons ?? throw new ArgumentNullException(nameof(largeIcons));
        _requestRepaint = requestRepaint ?? throw new ArgumentNullException(nameof(requestRepaint));
        _iconApplied = iconApplied;
        _shouldLoadLargeIcons = shouldLoadLargeIcons;
        _beginImageListDetach = beginImageListDetach;
    }

    /// <summary>
    /// Points the service at a different ImageList pair (e.g. after an icon
    /// size change swapped the active sets). Callers should cancel in-flight
    /// requests first so their bitmaps don't land in the outgoing lists.
    /// </summary>
    public void SwapImageLists(ImageList smallIcons, ImageList largeIcons)
    {
        _smallIcons = smallIcons;
        _largeIcons = largeIcons;
    }

    public void Start()
    {
        if (_worker != null) return;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "SpeedExplorer.IconLoadService"
        };
        try { _worker.SetApartmentState(ApartmentState.STA); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        _worker.Start();
    }

    public void Stop()
    {
        _stop = true;
        _signal.Set();
    }

    public void Dispose()
    {
        Stop();
        try { _worker?.Join(500); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        DrainReadyQueue();
        _signal.Dispose();
    }

    public void CancelPending()
    {
        Interlocked.Increment(ref _generation);
        lock (_pending)
        {
            _pending.Clear();
            _prioritizedPending.Clear();
        }
        while (_visibleHighQueue.TryDequeue(out _)) { }
        while (_highQueue.TryDequeue(out _)) { }
        while (_visibleQueue.TryDequeue(out _)) { }
        while (_lowQueue.TryDequeue(out _)) { }
        _thumbnailRetryAfter.Clear();
        DrainReadyQueue();
        _signal.Set();
    }

    public void InvalidateCachedIcon(string keyOrPath)
    {
        if (string.IsNullOrWhiteSpace(keyOrPath))
            return;

        lock (_pending)
        {
            _pending.Remove(keyOrPath);
            _prioritizedPending.Remove(keyOrPath);
        }
        _thumbnailRetryAfter.TryRemove(keyOrPath, out _);

        void RemoveCached()
        {
            using var scope = _beginImageListDetach?.Invoke();
            try { _smallIcons.Images.RemoveByKey(keyOrPath); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            try { _largeIcons.Images.RemoveByKey(keyOrPath); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }

        if (_ui.IsDisposed)
            return;

        if (_ui.InvokeRequired)
        {
            try { _ui.BeginInvoke((Action)RemoveCached); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }
        else
        {
            RemoveCached();
        }
    }

    public void ResetVisiblePriorities()
    {
        while (_visibleHighQueue.TryDequeue(out var req))
        {
            bool isCurrentRequest;
            lock (_pending)
            {
                isCurrentRequest = _pending.TryGetValue(req.KeyOrPath, out long requestId) && requestId == req.RequestId;
                if (isCurrentRequest)
                    _prioritizedPending.Remove(req.KeyOrPath);
            }

            if (isCurrentRequest)
                _highQueue.Enqueue(req);
        }

        while (_visibleQueue.TryDequeue(out var req))
        {
            bool isCurrentRequest;
            lock (_pending)
            {
                isCurrentRequest = _pending.TryGetValue(req.KeyOrPath, out long requestId) && requestId == req.RequestId;
                if (isCurrentRequest)
                    _prioritizedPending.Remove(req.KeyOrPath);
            }

            if (isCurrentRequest)
                _lowQueue.Enqueue(req);
        }
    }

    /// <summary>
    /// Drops queued thumbnail work when Tiles settles on a new viewport.
    /// A currently running extraction is allowed to finish.
    /// </summary>
    public void DiscardQueuedLowPriorityLoads()
    {
        DiscardQueuedLowPriorityLoads(_visibleQueue);
        DiscardQueuedLowPriorityLoads(_lowQueue);
    }

    private void DiscardQueuedLowPriorityLoads(ConcurrentQueue<IconLoadRequest> queue)
    {
        while (queue.TryDequeue(out var req))
            RemovePendingRequest(req);
    }

    public void EnsureGenericIcon(string key, string extension, bool isDirectory, bool colored, bool lowPriority = false)
    {
        if (_smallIcons.Images.ContainsKey(key))
            return;
        string lookupPath = isDirectory ? "C:\\DummyFolder" : extension;
        QueueIconLoad(key, isDirectory, colored, lowPriority: lowPriority, lookupPath: lookupPath);
    }

    public void QueueIconLoad(string keyOrPath, bool isDirectory, bool colored, bool lowPriority = false, string? lookupPath = null, bool prioritize = false, bool forceReload = false)
    {
        if (string.IsNullOrWhiteSpace(keyOrPath))
            return;

        if (AppSettings.Current.ShowThumbnails &&
            !isDirectory &&
            (keyOrPath.Contains("\\") || keyOrPath.Contains("/")) &&
            FileSystemService.IsImageFile(keyOrPath) &&
            _thumbnailRetryAfter.TryGetValue(keyOrPath, out long retryAfter) &&
            Environment.TickCount64 < retryAfter)
        {
            return;
        }

        bool effectiveLowPriority = lowPriority;
        if (!effectiveLowPriority &&
            (keyOrPath.Contains("\\") || keyOrPath.Contains("/")) &&
            AppSettings.Current.ShowThumbnails &&
            FileSystemService.IsImageFile(keyOrPath))
        {
            effectiveLowPriority = true;
        }

        IconLoadRequest req;
        lock (_pending)
        {
            if (_pending.TryGetValue(keyOrPath, out long existingRequestId))
            {
                // A request already being extracted cannot be promoted by
                // adding a duplicate. Let that one finish and keep its tile
                // binding current.
                if (prioritize && !forceReload && _activeRequestId == existingRequestId)
                    return;

                // Work already queued for an older viewport can be promoted
                // without waiting for the background queue to reach it.
                if (!prioritize)
                    return;
                bool alreadyPrioritized = !_prioritizedPending.Add(keyOrPath);
                if (alreadyPrioritized && !forceReload)
                    return;
            }
            else if (prioritize)
            {
                _prioritizedPending.Add(keyOrPath);
            }

            req = new IconLoadRequest
            {
                Generation = _generation,
                RequestId = Interlocked.Increment(ref _nextRequestId),
                KeyOrPath = keyOrPath,
                LookupPath = lookupPath,
                IsDirectory = isDirectory,
                Colored = colored,
                LowPriority = effectiveLowPriority,
                ForceReload = forceReload
            };
            _pending[keyOrPath] = req.RequestId;
        }

        if (prioritize && effectiveLowPriority)
            _visibleQueue.Enqueue(req);
        else if (prioritize)
            _visibleHighQueue.Enqueue(req);
        else if (effectiveLowPriority)
            _lowQueue.Enqueue(req);
        else
            _highQueue.Enqueue(req);

        _signal.Set();
    }

    public int PendingCount
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count;
            }
        }
    }

    public int QueueCount => _visibleHighQueue.Count + _highQueue.Count + _visibleQueue.Count + _lowQueue.Count;

    public bool SuspendLowPriority
    {
        get => _suspendLowPriority;
        set
        {
            _suspendLowPriority = value;
            if (!value)
                _signal.Set();
        }
    }

    private void WorkerLoop()
    {
        while (!_stop)
        {
            IconLoadRequest req;
            if (_visibleHighQueue.TryDequeue(out req))
            {
                // Stable-viewport icons go ahead of background icon requests.
            }
            else if (!_suspendLowPriority && _visibleQueue.TryDequeue(out req))
            {
                // Newly visible thumbnails take precedence over queued work
                // for rows that are no longer on screen.
            }
            else if (!_highQueue.TryDequeue(out req))
            {
                if (_suspendLowPriority || !_lowQueue.TryDequeue(out req))
                {
                    _signal.WaitOne(250);
                    continue;
                }
            }

            if (!TryMarkRequestActive(req))
            {
                RemovePendingRequest(req);
                continue;
            }

            // Thumbnail extraction is background work. Keep it below the UI
            // thread's priority so decoding a batch of large images cannot
            // starve interaction on lower-core machines.
            try
            {
                Thread.CurrentThread.Priority = req.LowPriority
                    ? ThreadPriority.BelowNormal
                    : ThreadPriority.Normal;
            }
            catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }

            try
            {
                string keyOrPath = req.KeyOrPath;
                bool isDirectory = req.IsDirectory;
                bool colored = req.Colored;

                bool isUnique = keyOrPath.Contains("\\") || keyOrPath.Contains("/");

                string lookupPath;
                bool isImage = false;

                if (!string.IsNullOrWhiteSpace(req.LookupPath))
                {
                    lookupPath = req.LookupPath!;
                    isImage = !isDirectory && FileSystemService.IsImageFile(lookupPath);
                }
                else if (isUnique)
                {
                    lookupPath = keyOrPath;
                    isImage = FileSystemService.IsImageFile(lookupPath);
                }
                else if (isDirectory || keyOrPath.Contains("folder", StringComparison.OrdinalIgnoreCase))
                {
                    lookupPath = "C:\\DummyFolder";
                }
                else
                {
                    if (keyOrPath.StartsWith("gray_", StringComparison.OrdinalIgnoreCase))
                        lookupPath = keyOrPath.Substring(5);
                    else if (keyOrPath.StartsWith("sys_", StringComparison.OrdinalIgnoreCase))
                        lookupPath = keyOrPath.Substring(4);
                    else
                        lookupPath = keyOrPath;
                }

                Bitmap? smallIcon = null;
                Bitmap? largeIcon = null;
                // A tile-entry refresh must extract a true large source even if
                // this request was originally queued while Details was active.
                bool needLarge =
                    req.ForceReload ||
                    (_shouldLoadLargeIcons?.Invoke() ?? true) ||
                    _largeIcons.ImageSize.Width > 48 ||
                    _smallIcons.ImageSize.Width > 48;
                bool isUniqueImageThumbnail = isUnique && isImage && AppSettings.Current.ShowThumbnails;
                bool useSingleTileThumbnailSource =
                    (_shouldLoadLargeIcons?.Invoke() ?? false) &&
                    needLarge &&
                    _largeIcons.ImageSize.Width > _smallIcons.ImageSize.Width;

                // Large unique shell icons are expensive to extract. For tile
                // and other high-resolution views, ask the shell once at the
                // larger size and derive the small-list image from that result.
                // The small and large ImageLists still receive independent bitmaps.
                bool useSingleUniqueIconSource = isUnique &&
                                                 !isImage &&
                                                 needLarge &&
                                                 _smallIcons.ImageSize.Width >= 40 &&
                                                 _largeIcons.ImageSize.Width > _smallIcons.ImageSize.Width;
                if (useSingleUniqueIconSource)
                {
                    largeIcon = IconHelper.GetIconSized(lookupPath, isDirectory, _largeIcons.ImageSize.Width, isUnique, grayscale: !colored);
                    if (largeIcon != null)
                        smallIcon = ResizeBitmapNoDispose(largeIcon, _smallIcons.ImageSize.Width);
                }

                if (isImage && AppSettings.Current.ShowThumbnails)
                {
                    if (!IsCurrentRequest(req)) continue;

                    if (useSingleTileThumbnailSource)
                    {
                        // Tiles need both ImageList sizes, but asking the shell
                        // for each size separately doubles thumbnail extraction.
                        // Fetch the larger tile thumbnail once and derive the
                        // paired small image from it.
                        largeIcon = IconHelper.GetThumbnail(lookupPath, _largeIcons.ImageSize.Width);
                        if (!IsCurrentRequest(req))
                        {
                            try { largeIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                            continue;
                        }
                        if (largeIcon != null)
                            smallIcon = ResizeBitmapNoDispose(largeIcon, _smallIcons.ImageSize.Width);
                    }
                    else
                    {
                        smallIcon = IconHelper.GetThumbnail(lookupPath, _smallIcons.ImageSize.Width);
                        if (!IsCurrentRequest(req))
                        {
                            try { smallIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                            continue;
                        }
                        if (needLarge && smallIcon != null)
                            largeIcon = IconHelper.GetThumbnail(lookupPath, _largeIcons.ImageSize.Width);
                        else if (smallIcon != null)
                            largeIcon = ResizeBitmapNoDispose(smallIcon, _largeIcons.ImageSize.Width);
                    }
                }

                if (smallIcon != null && largeIcon == null)
                    largeIcon = ResizeBitmapNoDispose(smallIcon, _largeIcons.ImageSize.Width);

                if (isUniqueImageThumbnail && smallIcon == null)
                {
                    _thumbnailRetryAfter[keyOrPath] = Environment.TickCount64 + UniqueImageRetryDelayMs;
                    try { largeIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    continue;
                }

                if (smallIcon == null)
                {
                    if (isImage && !isDirectory)
                        smallIcon = IconHelper.GetStockImageFileIconSized(_smallIcons.ImageSize.Width, grayscale: !colored);
                    smallIcon ??= IconHelper.GetIconSized(lookupPath, isDirectory, _smallIcons.ImageSize.Width, isUnique, grayscale: !colored);
                    smallIcon ??= GetFallbackIconBitmap(lookupPath, isDirectory, _smallIcons.ImageSize.Width, colored);
                }
                if (largeIcon == null)
                {
                    if (needLarge)
                    {
                        if (isImage && !isDirectory)
                            largeIcon = IconHelper.GetStockImageFileIconSized(_largeIcons.ImageSize.Width, grayscale: !colored);
                        largeIcon ??= IconHelper.GetIconSized(lookupPath, isDirectory, _largeIcons.ImageSize.Width, isUnique, grayscale: !colored);
                        largeIcon ??= GetFallbackIconBitmap(lookupPath, isDirectory, _largeIcons.ImageSize.Width, colored);
                    }
                    else if (smallIcon != null)
                        largeIcon ??= ResizeBitmapNoDispose(smallIcon, _largeIcons.ImageSize.Width);
                }

                if (isUniqueImageThumbnail)
                    _thumbnailRetryAfter.TryRemove(keyOrPath, out _);

                if (smallIcon == null || largeIcon == null)
                {
                    try { smallIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    try { largeIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    continue;
                }

                if (!_ui.IsHandleCreated || _ui.IsDisposed)
                {
                    smallIcon.Dispose();
                    largeIcon.Dispose();
                    continue;
                }

                if (!IsCurrentRequest(req))
                {
                    smallIcon.Dispose();
                    largeIcon.Dispose();
                    continue;
                }

                _ready.Enqueue(new ReadyIcon
                {
                    Generation = req.Generation,
                    KeyOrPath = keyOrPath,
                    SmallIcon = smallIcon,
                    LargeIcon = largeIcon,
                    ForceReload = req.ForceReload
                });
                RequestFlushReady();
                smallIcon = null;
                largeIcon = null;
            }
            catch (Exception ex) { Debug.WriteLine($"IconLoadService.WorkerLoop error for '{req.KeyOrPath}': {ex.Message}"); }
            finally
            {
                RemovePendingRequest(req);
            }
        }
    }

    private bool IsCurrentRequest(IconLoadRequest req)
    {
        if (req.Generation != _generation)
            return false;

        lock (_pending)
            return _pending.TryGetValue(req.KeyOrPath, out long requestId) && requestId == req.RequestId;
    }

    private bool TryMarkRequestActive(IconLoadRequest req)
    {
        if (req.Generation != _generation)
            return false;

        lock (_pending)
        {
            if (!_pending.TryGetValue(req.KeyOrPath, out long requestId) || requestId != req.RequestId)
                return false;

            _activeRequestId = req.RequestId;
            return true;
        }
    }

    private void RemovePendingRequest(IconLoadRequest req)
    {
        lock (_pending)
        {
            if (_pending.TryGetValue(req.KeyOrPath, out long requestId) && requestId == req.RequestId)
            {
                _pending.Remove(req.KeyOrPath);
                _prioritizedPending.Remove(req.KeyOrPath);
            }
            if (_activeRequestId == req.RequestId)
                _activeRequestId = 0;
        }
    }

    private void RequestFlushReady()
    {
        if (_ui.IsDisposed || !_ui.IsHandleCreated)
            return;
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 1)
            return;

        try
        {
            _ui.BeginInvoke(new Action(FlushReadyQueueOnUi));
        }
        catch
        {
            Interlocked.Exchange(ref _flushScheduled, 0);
        }
    }

    private void FlushReadyQueueOnUi()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);

        if (_ui.IsDisposed || !_ui.IsHandleCreated)
        {
            DrainReadyQueue();
            return;
        }

        bool anyAdded = false;
        int processed = 0;
        List<string>? appliedKeys = null;

        // Keep Tile mode responsive on image-heavy folders by applying one
        // worker result per UI callback and coalescing repaint through the timer.
        int maxReadyPerFlush = _shouldLoadLargeIcons?.Invoke() == true ? 1 : 64;

        // Mutating an ImageList bound to a huge concrete Tile list forces the
        // ListView to re-sync every item on the change notification: measured
        // at ~290ms per add with 40k items, growing to seconds once many items
        // carry image keys. Detaching the lists for the duration of the
        // mutation avoids that; the rebind is cheap and happens before any
        // paint can interleave (same UI callback). The owner's callback
        // returns null outside Tiles mode, where the list is virtual anyway.
        IDisposable? imageListScope = _beginImageListDetach?.Invoke();
        try
        {
            while (processed < maxReadyPerFlush && _ready.TryDequeue(out var ready))
            {
                processed++;
                try
                {
                    if (ready.Generation != _generation)
                        continue;
                    if (ready.SmallIcon == null || ready.LargeIcon == null)
                        continue;

                    bool isUnique = ready.KeyOrPath.Contains("\\") || ready.KeyOrPath.Contains("/");
                    bool isCached = _smallIcons.Images.ContainsKey(ready.KeyOrPath) ||
                                    _largeIcons.Images.ContainsKey(ready.KeyOrPath);
                    if (isCached)
                    {
                        if (ready.ForceReload)
                        {
                            // Keep the existing indices stable: ListView items and
                            // the paired small/large lists share those indices.
                            int smallIndex = _smallIcons.Images.IndexOfKey(ready.KeyOrPath);
                            int largeIndex = _largeIcons.Images.IndexOfKey(ready.KeyOrPath);
                            if (smallIndex >= 0)
                                _smallIcons.Images[smallIndex] = ready.SmallIcon;
                            else
                                _smallIcons.Images.Add(ready.KeyOrPath, ready.SmallIcon);

                            if (largeIndex >= 0)
                                _largeIcons.Images[largeIndex] = ready.LargeIcon;
                            else
                                _largeIcons.Images.Add(ready.KeyOrPath, ready.LargeIcon);

                            ready.SmallIcon = null;
                            ready.LargeIcon = null;
                            anyAdded = true;
                            if (_iconApplied != null)
                            {
                                appliedKeys ??= new List<string>(8);
                                appliedKeys.Add(ready.KeyOrPath);
                            }
                            continue;
                        }

                        if (!isUnique)
                            continue;

                        try
                        {
                            _smallIcons.Images.RemoveByKey(ready.KeyOrPath);
                            _largeIcons.Images.RemoveByKey(ready.KeyOrPath);
                        }
                        catch
                        {
                            continue;
                        }
                    }

                    _smallIcons.Images.Add(ready.KeyOrPath, ready.SmallIcon);
                    _largeIcons.Images.Add(ready.KeyOrPath, ready.LargeIcon);
                    ready.SmallIcon = null;
                    ready.LargeIcon = null;
                    anyAdded = true;
                    if (_iconApplied != null)
                    {
                        appliedKeys ??= new List<string>(8);
                        appliedKeys.Add(ready.KeyOrPath);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"IconLoadService.FlushReadyQueueOnUi error for '{ready.KeyOrPath}': {ex.Message}");
                }
                finally
                {
                    try { ready.SmallIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                    try { ready.LargeIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                }
            }
        }
        finally
        {
            imageListScope?.Dispose();
        }

        if (anyAdded)
        {
            _requestRepaint();
            if (_iconApplied != null && appliedKeys != null)
            {
                for (int i = 0; i < appliedKeys.Count; i++)
                {
                    try { _iconApplied(appliedKeys[i]); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
                }
            }
        }

        if (!_ready.IsEmpty)
            RequestFlushReady();
    }

    private void DrainReadyQueue()
    {
        while (_ready.TryDequeue(out var ready))
        {
            try { ready.SmallIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
            try { ready.LargeIcon?.Dispose(); } catch (Exception __ex) { System.Diagnostics.Debug.WriteLine(__ex); }
        }
    }

    private static Bitmap ResizeBitmapNoDispose(Bitmap source, int size)
    {
        var result = new Bitmap(size, size);
        using var g = Graphics.FromImage(result);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(source, 0, 0, size, size);
        return result;
    }

    private Bitmap? GetFallbackIconBitmap(string lookupPath, bool isDirectory, int targetSize, bool colored)
    {
        bool isImage = !isDirectory && FileSystemService.IsImageFile(lookupPath);
        string key = isDirectory
            ? "folder"
            : (isImage ? (colored ? "sys_image" : "gray_image") : "file");

        try
        {
            Image? img = null;
            if (_smallIcons.Images.ContainsKey(key))
                img = _smallIcons.Images[key];
            if (img == null && isImage && _smallIcons.Images.ContainsKey("image"))
                img = _smallIcons.Images["image"];
            if ((img == null || img.Width <= 0 || img.Height <= 0) && _largeIcons.Images.ContainsKey(key))
                img = _largeIcons.Images[key];
            if (img == null)
                return null;

            var bmp = new Bitmap(targetSize, targetSize);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(img, 0, 0, targetSize, targetSize);
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
