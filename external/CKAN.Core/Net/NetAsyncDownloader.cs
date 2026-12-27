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
        /// 保留原签名，内部转发给 PCL 下载引擎执行。
        /// </summary>
        public void DownloadAndWait(IReadOnlyCollection<DownloadTarget> targets)
        {
            if (targets.Count == 0)
            {
                return;
            }

            var errors = new List<KeyValuePair<DownloadTarget, Exception>>();
            var batchTotal = targets.Sum(t => Math.Max(0L, t.size));
            long completedBytes = 0;

            rateCounter.Start();
            try
            {
                foreach (var target in targets)
                {
                    if (cancelToken.IsCancellationRequested)
                    {
                        throw new CancelledActionKraken(Properties.Resources.NetAsyncDownloaderCancelled);
                    }

                    var urls = BuildUrlList(target.urls);
                    if (urls.Count == 0)
                    {
                        var noUrlError = new UriFormatException("没有可用的下载地址");
                        errors.Add(new KeyValuePair<DownloadTarget, Exception>(target, noUrlError));
                        FireCompleted(target, noUrlError, null, "");
                        continue;
                    }

                    // Encode spaces to avoid confusing URL parsers
                    User.RaiseMessage(Properties.Resources.NetAsyncDownloaderDownloading,
                        urls[0].Replace(" ", "%20"));

                    Exception? error = null;
                    string? etag = null;
                    var hash = "";
                    try
                    {
                        DownloadTargetCore(target, urls, batchTotal, completedBytes, out etag, out hash);
                    }
                    catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
                    {
                        log.Debug("Throwing cancellation kraken");
                        throw new CancelledActionKraken(Properties.Resources.NetAsyncDownloaderCancelled);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }

                    if (error != null)
                    {
                        log.InfoFormat("Error downloading {0}: {1}", string.Join(", ", urls), error.Message);
                        errors.Add(new KeyValuePair<DownloadTarget, Exception>(target, error));
                    }
                    else
                    {
                        log.InfoFormat("Finished downloading {0}", string.Join(", ", urls));
                    }

                    completedBytes += Math.Max(0L, target.size);

                    try
                    {
                        onOneCompleted?.Invoke(target, error, etag, hash);
                    }
                    catch (Exception ex)
                    {
                        log.Warn("onOneCompleted threw", ex);
                        errors.Add(new KeyValuePair<DownloadTarget, Exception>(target, ex));
                    }
                }
            }
            finally
            {
                rateCounter.Stop();
            }

            if (errors.Count > 0)
            {
                throw new DownloadErrorsKraken(errors);
            }

            log.Debug("Done downloading");
        }

        private void FireCompleted(DownloadTarget target, Exception? error, string? etag, string hash)
        {
            try
            {
                onOneCompleted?.Invoke(target, error, etag, hash);
            }
            catch (Exception ex)
            {
                log.Warn("onOneCompleted threw", ex);
            }
        }

        /// <summary>
        /// 把 CKAN 的下载目标转发给 PCL 下载引擎执行。
        /// </summary>
        private void DownloadTargetCore(DownloadTarget target,
                                        List<string>   urls,
                                        long           batchTotal,
                                        long           completedBytes,
                                        out string?    etag,
                                        out string     hash)
        {
            etag = null;
            hash = "";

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
                        ReportProgress(target, total, tracked.DownloadedBytes, batchTotal, completedBytes);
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
                    ReportProgress(target, target.size, 0, batchTotal, completedBytes);
                }

                PCL.Network.FileDownloader.DownloadAsync(
                        urls,
                        localPath,
                        useBrowserUserAgent: false,
                        customUserAgent: userAgent,
                        cancellationToken: cancelToken,
                        enableParallelChunks: true,
                        trackedFile: tracked)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();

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

                ReportProgress(target, Math.Max(target.size, 0),
                    Math.Max(0L, target.size), batchTotal, completedBytes);
            }
            finally
            {
                pumpCts.Cancel();
                try { pump.Wait(1000); } catch { }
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

        private void ReportProgress(DownloadTarget target,
                                    long           total,
                                    long           downloaded,
                                    long           batchTotal,
                                    long           completedBytes)
        {
            var remaining = total > 0 ? Math.Max(0L, total - downloaded) : 0L;
            try
            {
                TargetProgress?.Invoke(target, remaining, total);
            }
            catch (Exception ex)
            {
                log.Debug("TargetProgress handler failed", ex);
            }

            if (batchTotal > 0)
            {
                rateCounter.Size = batchTotal;
                rateCounter.BytesLeft = Math.Max(0L, batchTotal - completedBytes - downloaded);
            }
            else
            {
                // 元数据缺大小时按原版语义保持 Size=0、BytesLeft 为负数，
                // 供 StringBuilderUser 用 ExpectedBytes 换算百分比。
                rateCounter.Size = 0;
                rateCounter.BytesLeft = -(completedBytes + downloaded);
            }

            try
            {
                OverallProgress?.Invoke(rateCounter);
            }
            catch (Exception ex)
            {
                log.Debug("OverallProgress handler failed", ex);
            }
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
    }
}