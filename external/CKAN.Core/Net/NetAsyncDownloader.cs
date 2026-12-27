using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using log4net;

namespace CKAN
{
    /// <summary>
    /// Download lots of files at once!
    ///
    /// PCL-KSP：原版 CKAN 基于 WebClient 的下载实现已被掏空，保留对外 API（构造函数、事件、
    /// DownloadAndWait、DownloadWithProgress），实际下载静默转发给 PCL 下载引擎
    /// （PCL.Network.FileDownloader，自带分段/重试/超时控制）。
    /// 多个目标并行下载：同时进行的文件数受 PCL 下载连接数设置限制，连接总量与限速由 PCL 的
    /// DownloadResourceManager 统一协调。
    /// GitHub 加速前缀（镜像）在这里统一处理：github.com 地址会被改写为
    /// 「加速前缀 + 原地址」优先尝试，原始地址保留在列表里作为回退。
    /// </summary>
    public partial class NetAsyncDownloader
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(NetAsyncDownloader));

        public  readonly IUser  User;
        private readonly string userAgent;
        private readonly Func<HashAlgorithm?> getHashAlgo;

        /// <summary>
        /// Raised when data arrives for a download
        /// </summary>
        public event Action<DownloadTarget, long, long>? TargetProgress;
        public event Action<ByteRateCounter>?            OverallProgress;

        /// <summary>
        /// Invoked when a download completes or fails.
        /// </summary>
        /// <param>The download that is done</param>
        /// <param>Exception thrown if failed</param>
        /// <param>ETag of the URL</param>
        public event Action<DownloadTarget, Exception?, string?, string>? onOneCompleted;

        /// <summary>由启动器注入：是否启用 GitHub 加速前缀（镜像）。</summary>
        public static bool GitHubAccelerationEnabled { get; set; }

        /// <summary>由启动器注入：GitHub 加速前缀，如 https://ghfast.top/，直接拼在原地址前。</summary>
        public static string GitHubAccelerationPrefix { get; set; } = "";

        private readonly ByteRateCounter rateCounter = new ByteRateCounter();
        private readonly CancellationToken cancelToken;

        // 并行下载时多个目标线程共用这些状态：进度/完成/消息回调统一在主锁内串行触发，
        // 避免订阅方（StringBuilderUser 事件、NetModuleCache、RepositoryDataManager 等）被并发调用。
        private readonly object progressGate = new object();
        private readonly object completionGate = new object();
        private readonly object messageGate = new object();

        /// <summary>并行下载的最大同时文件数（对齐 PCL LoaderDownload 的口径：用户设置的下载连接数）。</summary>
        private static int MaxParallelDownloads
            => Math.Clamp(PCL.Network.NetFacade.NetTaskConnectionLimit,
                          1,
                          PCL.Network.NetFacade.NetTaskConnectionLimitMax);

        /// <summary>
        /// Returns a perfectly boring NetAsyncDownloader
        /// </summary>
        public NetAsyncDownloader(IUser user,
                                  Func<HashAlgorithm?> getHashAlgo,
                                  string? userAgent = null,
                                  CancellationToken cancelToken = default)
        {
            User = user;
            this.userAgent = userAgent ?? Net.UserAgentString;
            this.getHashAlgo = getHashAlgo;
            this.cancelToken = cancelToken;
        }

        public static void DownloadWithProgress(IReadOnlyCollection<DownloadTarget> downloadTargets,
                                                string?                             userAgent,
                                                IUser?                              user = null)
        {
            var downloader = new NetAsyncDownloader(user ?? new NullUser(), () => null, userAgent);
            downloader.onOneCompleted += (target, error, etag, hash) =>
            {
                if (error != null)
                {
                    user?.RaiseError("{0}", error.ToString());
                }
            };
            downloader.DownloadAndWait(downloadTargets);
        }

        /// <summary>
        /// Start a new batch of downloads.
        /// 保留原签名，内部把每个 target 转发给 PCL 下载引擎并行执行。
        /// </summary>
        public void DownloadAndWait(IReadOnlyCollection<DownloadTarget> targets)
        {
            if (targets.Count == 0)
            {
                return;
            }

            var targetList = targets.ToList();
            var count = targetList.Count;
            var batchTotal = targetList.Sum(t => Math.Max(0L, t.size));
            var progress = new BatchProgress(this, batchTotal, count);

            var downloadErrors = new Exception?[count];
            var handlerErrors = new Exception?[count];
            var cancelled = new bool[count];

            var maxParallel = Math.Max(1, Math.Min(count, MaxParallelDownloads));
            using var slots = new SemaphoreSlim(maxParallel, maxParallel);

            rateCounter.Start();
            try
            {
                var tasks = new Task[count];
                for (var i = 0; i < count; i++)
                {
                    var index = i;
                    tasks[i] = Task.Run(() => RunTargetAsync(index, targetList[index], progress, slots,
                                                             downloadErrors, handlerErrors, cancelled));
                }
                Task.WhenAll(tasks).GetAwaiter().GetResult();
            }
            finally
            {
                rateCounter.Stop();
            }

            if (cancelToken.IsCancellationRequested || cancelled.Any(c => c))
            {
                log.Debug("Throwing cancellation kraken");
                throw new CancelledActionKraken(Properties.Resources.NetAsyncDownloaderCancelled);
            }

            var errors = new List<KeyValuePair<DownloadTarget, Exception>>();
            for (var i = 0; i < count; i++)
            {
                if (downloadErrors[i] is Exception downloadError)
                {
                    errors.Add(new KeyValuePair<DownloadTarget, Exception>(targetList[i], downloadError));
                }
                if (handlerErrors[i] is Exception handlerError)
                {
                    errors.Add(new KeyValuePair<DownloadTarget, Exception>(targetList[i], handlerError));
                }
            }

            if (errors.Count > 0)
            {
                throw new DownloadErrorsKraken(errors);
            }

            log.Debug("Done downloading");
        }

        private async Task RunTargetAsync(int index,
                                          DownloadTarget target,
                                          BatchProgress progress,
                                          SemaphoreSlim slots,
                                          Exception?[] downloadErrors,
                                          Exception?[] handlerErrors,
                                          bool[] cancelled)
        {
            var entered = false;
            try
            {
                try
                {
                    await slots.WaitAsync(cancelToken).ConfigureAwait(false);
                    entered = true;
                }
                catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                {
                    cancelled[index] = true;
                    return;
                }

                if (cancelToken.IsCancellationRequested)
                {
                    cancelled[index] = true;
                    return;
                }

                var urls = BuildUrlList(target.urls);
                if (urls.Count == 0)
                {
                    var noUrlError = new UriFormatException("没有可用的下载地址");
                    downloadErrors[index] = noUrlError;
                    handlerErrors[index] = FireCompleted(target, noUrlError, null, "");
                    return;
                }

                // Encode spaces to avoid confusing URL parsers
                lock (messageGate)
                {
                    User.RaiseMessage(Properties.Resources.NetAsyncDownloaderDownloading,
                        urls[0].Replace(" ", "%20"));
                }

                Exception? error = null;
                string? etag = null;
                var hash = "";
                try
                {
                    (etag, hash) = await DownloadTargetCoreAsync(target, urls, index, progress)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                {
                    cancelled[index] = true;
                    return;
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                progress.MarkCompleted(index, Math.Max(0L, target.size));

                if (error != null)
                {
                    log.InfoFormat("Error downloading {0}: {1}", string.Join(", ", urls), error.Message);
                    downloadErrors[index] = error;
                }
                else
                {
                    log.InfoFormat("Finished downloading {0}", string.Join(", ", urls));
                }

                handlerErrors[index] = FireCompleted(target, error, etag, hash);
            }
            catch (Exception ex)
            {
                downloadErrors[index] = ex;
                log.Warn("Download target task failed", ex);
            }
            finally
            {
                if (entered)
                {
                    slots.Release();
                }
            }
        }

        private Exception? FireCompleted(DownloadTarget target, Exception? error, string? etag, string hash)
        {
            try
            {
                lock (completionGate)
                {
                    onOneCompleted?.Invoke(target, error, etag, hash);
                }
                return null;
            }
            catch (Exception ex)
            {
                log.Warn("onOneCompleted threw", ex);
                return ex;
            }
        }

        /// <summary>
        /// 把 CKAN 的下载目标转发给 PCL 下载引擎执行。
        /// </summary>
        private async Task<(string? etag, string hash)> DownloadTargetCoreAsync(
            DownloadTarget target,
            List<string>   urls,
            int            index,
            BatchProgress  progress)
        {
            string? etag = null;
            var hash = "";

            string localPath;
            string? tempFile = null;
            if (target is DownloadTargetFile fileTarget)
            {
                localPath = fileTarget.filename;
            }
            else
            {
                tempFile = Path.GetTempFileName();
                localPath = tempFile;
            }

            var tracked = new PCL.Network.DownloadFile(urls, localPath, customUserAgent: userAgent);
            using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
            var pump = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        var total = tracked.TotalSize > 0 ? tracked.TotalSize : target.size;
                        progress.Report(index, target, total, tracked.DownloadedBytes);
                        await Task.Delay(200, pumpCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        log.Debug("Progress pump failed", ex);
                        break;
                    }
                }
            });

            try
            {
                if (target.size > 0)
                {
                    progress.Report(index, target, target.size, 0);
                }

                await PCL.Network.FileDownloader.DownloadAsync(
                        urls,
                        localPath,
                        useBrowserUserAgent: false,
                        customUserAgent: userAgent,
                        cancellationToken: cancelToken,
                        enableParallelChunks: true,
                        trackedFile: tracked)
                    .ConfigureAwait(false);

                // CKAN 仓库元数据靠 ETag 判断能否跳过下次刷新；PCL 下载器不回传响应头，这里对仓库流目标补一次 HEAD 取 ETag
                if (target is DownloadTargetStream && target.urls.Count > 0)
                {
                    try
                    {
                        etag = Net.CurrentETag(target.urls[0]);
                    }
                    catch (Exception ex)
                    {
                        log.Debug("获取 ETag 失败", ex);
                    }
                }

                // 计算哈希（在删除临时文件之前）
                try
                {
                    var algo = getHashAlgo?.Invoke();
                    if (algo != null)
                    {
                        using var fs = File.OpenRead(localPath);
                        hash = BitConverter.ToString(algo.ComputeHash(fs)).Replace("-", "");
                    }
                }
                catch (Exception ex)
                {
                    log.Warn("计算文件哈希失败", ex);
                }

                if (target is DownloadTargetStream streamTarget)
                {
                    using var fs = File.OpenRead(localPath);
                    streamTarget.contents.SetLength(0);
                    fs.CopyTo(streamTarget.contents);
                    streamTarget.contents.Position = 0;
                }

                try
                {
                    target.CalculateSize();
                }
                catch (Exception ex)
                {
                    log.Debug("CalculateSize failed", ex);
                }

                var finalSize = Math.Max(target.size, 0L);
                var finalDownloaded = finalSize > 0 ? finalSize : Math.Max(0L, tracked.DownloadedBytes);
                progress.Report(index, target,
                    finalSize > 0 ? finalSize : finalDownloaded,
                    finalDownloaded);

                return (etag, hash);
            }
            finally
            {
                pumpCts.Cancel();
                try { await pump.ConfigureAwait(false); } catch { }
                if (tempFile != null)
                {
                    TryDelete(tempFile);
                }
            }
        }

        /// <summary>
        /// 把 github.com 的下载地址改写成「加速前缀 + 原地址」优先尝试，原始地址保留作回退。
        /// </summary>
        private static List<string> BuildUrlList(IEnumerable<Uri> uris)
        {
            var result = new List<string>();
            var prefix = GitHubAccelerationEnabled ? NormalizePrefix(GitHubAccelerationPrefix) : "";
            foreach (var uri in uris)
            {
                if (uri == null)
                {
                    continue;
                }
                var original = uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.ToString();
                if (string.IsNullOrWhiteSpace(original))
                {
                    continue;
                }
                if (prefix.Length > 0
                    && uri.IsAbsoluteUri
                    && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                {
                    var accelerated = prefix + original;
                    if (!result.Contains(accelerated))
                    {
                        result.Add(accelerated);
                    }
                }
                if (!result.Contains(original))
                {
                    result.Add(original);
                }
            }
            return result;
        }

        private static string NormalizePrefix(string? prefix)
        {
            var p = prefix?.Trim() ?? "";
            if (p.Length == 0 || p.IndexOf('?') >= 0 || p.IndexOf('#') >= 0)
            {
                return "";
            }
            if (!p.EndsWith("/", StringComparison.Ordinal))
            {
                p += "/";
            }
            return p;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // best effort
            }
        }

        /// <summary>
        /// 并行批次的总体进度：每个目标维护“已计入”的字节数，汇总为总消耗后驱动 ByteRateCounter。
        /// 所有事件都在 progressGate 锁内触发，保证订阅方串行收到回调。
        /// </summary>
        private sealed class BatchProgress
        {
            private readonly NetAsyncDownloader owner;
            private readonly long batchTotal;
            private readonly long[] contributions;
            private long consumed;

            public BatchProgress(NetAsyncDownloader owner, long batchTotal, int count)
            {
                this.owner = owner;
                this.batchTotal = batchTotal;
                contributions = new long[count];
            }

            public void Report(int index, DownloadTarget target, long total, long downloaded)
            {
                var remaining = total > 0 ? Math.Max(0L, total - downloaded) : 0L;
                lock (owner.progressGate)
                {
                    SetContributionLocked(index, downloaded);
                    try
                    {
                        owner.TargetProgress?.Invoke(target, remaining, total);
                    }
                    catch (Exception ex)
                    {
                        log.Debug("TargetProgress handler failed", ex);
                    }
                    RaiseOverallLocked();
                }
            }

            public void MarkCompleted(int index, long completedSize)
            {
                lock (owner.progressGate)
                {
                    var value = completedSize > 0 ? completedSize : contributions[index];
                    if (value == contributions[index])
                    {
                        return;
                    }
                    SetContributionLocked(index, value);
                    RaiseOverallLocked();
                }
            }

            private void SetContributionLocked(int index, long value)
            {
                var clamped = Math.Max(0L, value);
                var delta = clamped - contributions[index];
                if (delta != 0)
                {
                    contributions[index] = clamped;
                    consumed += delta;
                }
            }

            private void RaiseOverallLocked()
            {
                if (batchTotal > 0)
                {
                    owner.rateCounter.Size = batchTotal;
                    owner.rateCounter.BytesLeft = Math.Max(0L, batchTotal - consumed);
                }
                else
                {
                    // 元数据缺大小时按原版语义保持 Size=0、BytesLeft 为负数，
                    // 供 StringBuilderUser 用 ExpectedBytes 换算百分比。
                    owner.rateCounter.Size = 0;
                    owner.rateCounter.BytesLeft = -consumed;
                }

                try
                {
                    owner.OverallProgress?.Invoke(owner.rateCounter);
                }
                catch (Exception ex)
                {
                    log.Debug("OverallProgress handler failed", ex);
                }
            }
        }
    }
}