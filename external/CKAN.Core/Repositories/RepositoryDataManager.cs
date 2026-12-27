using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

using Newtonsoft.Json;
using ChinhDo.Transactions;
using log4net;

using CKAN.IO;
using CKAN.Extensions;
using CKAN.Games;

namespace CKAN
{
    /// <summary>
    /// Retrieves data from repositories and provides access to it.
    /// Data is cached in memory and on disk to minimize reloading.
    /// </summary>
    public class RepositoryDataManager
    {
        /// <summary>
        /// Instantiate a repo data manager
        /// </summary>
        /// <param name="path">Directory to use as cache, defaults to APPDATA/CKAN/repos if null</param>
        public RepositoryDataManager(string? path = null)
        {
            reposDir = path ?? defaultReposDir;
            Directory.CreateDirectory(reposDir);
            loadETags();
        }

        #region Provide access to the data

        /// <summary>
        /// Return the cached available modules from a given set of repositories
        /// for a given identifier
        /// </summary>
        /// <param name="repos">The repositories we want to use</param>
        /// <param name="identifier">The identifier to look up</param>
        /// <returns>Sequence of available modules, if any</returns>
        public IEnumerable<AvailableModule> GetAvailableModules(IEnumerable<Repository>? repos,
                                                                string                   identifier)
            => GetRepoDatas(repos)
                .Select(data => data.AvailableModules?.GetValueOrDefault(identifier))
                .OfType<AvailableModule>();

        /// <summary>
        /// Return the cached available module dictionaries for a given set of repositories.
        /// That's a bit low-level for a public function, but the CompatibilitySorter
        /// makes some complex use of these dictionaries.
        /// </summary>
        /// <param name="repos">The repositories we want to use</param>
        /// <returns>Sequence of available module dictionaries</returns>
        public IEnumerable<Dictionary<string, AvailableModule>> GetAllAvailDicts(IEnumerable<Repository>? repos)
            => GetRepoDatas(repos).Select(data => data.AvailableModules)
                                  .OfType<Dictionary<string, AvailableModule>>()
                                  .Where(availMods => availMods.Count > 0);

        /// <summary>
        /// Return the cached AvailableModule objects from the given repositories.
        /// This should not hit the network; only Update() should do that.
        /// </summary>
        /// <param name="repos">Sequence of repositories to get modules from</param>
        /// <returns>Sequence of available modules</returns>
        public IEnumerable<AvailableModule> GetAllAvailableModules(IEnumerable<Repository>? repos)
            => GetAllAvailDicts(repos).SelectMany(d => d.Values);

        /// <summary>
        /// Get the cached download count for a given identifier
        /// </summary>
        /// <param name="repos">The repositories from which to get download count data</param>
        /// <param name="identifier">The identifier to look up</param>
        /// <returns>Number if found, else null</returns>
        public int? GetDownloadCount(IEnumerable<Repository>? repos, string identifier)
            => GetRepoDatas(repos).Select(data => data.DownloadCounts)
                                  .OfType<SortedDictionary<string, int>>()
                                  .Select(counts => counts.TryGetValue(identifier, out int val)
                                                        ? (int?)val : null)
                                  .FirstOrDefault(c => c != null);

        #endregion

        #region Manage the repo cache and files

        /// <summary>
        /// Load the cached data for the given repos, WITHOUT any network calls
        /// </summary>
        /// <param name="repos">Repositories for which to load data</param>
        /// <param name="percentProgress">Progress object for reporting percentage complete</param>
        public void Prepopulate(IReadOnlyCollection<Repository> repos,
                                IProgress<int>?                 percentProgress)
        {
            // Look up the sizes of repos that have uncached files
            var reposAndSizes = repos.Where(r => r.uri != null && !repositoriesData.ContainsKey(r))
                                     .Select(r => new Tuple<Repository, string>(r, GetRepoDataPath(r)))
                                     .Where(tuple => File.Exists(tuple.Item2))
                                     .Select(tuple => new Tuple<Repository, long>(tuple.Item1,
                                                                                  new FileInfo(tuple.Item2).Length))
                                     .ToList();
            // Translate from file group offsets to percent
            var progress = new ProgressScalePercentsByFileSizes(
                percentProgress, reposAndSizes.Select(tuple => tuple.Item2));
            foreach (var repo in reposAndSizes.Select(tuple => tuple.Item1))
            {
                LoadRepoData(repo, progress);
                progress.NextFile();
            }
        }

        public TimeSpan LastUpdate(IEnumerable<Repository> repos)
            => repos.Distinct().Where(repoDataStale)
                               .Select(RepoUpdateTimestamp)
                               .OfType<DateTime>()
                               .Select(dt => DateTime.Now - dt)
                               .DefaultIfEmpty(TimeSpan.Zero)
                               .Min();

        public static readonly TimeSpan TimeTillStale     = TimeSpan.FromDays(3);
        public static readonly TimeSpan TimeTillVeryStale = TimeSpan.FromDays(14);

        /// <summary>
        /// Values to describe the result of an attempted repository update.
        /// Failure is actually handled by throwing exceptions, so I'm not sure we need that.
        /// </summary>
        public enum UpdateResult
        {
            Failed,
            Updated,
            NoChanges,
            OutdatedClient,
        }

        /// <summary>
        /// Retrieve repository data from the network and store it in the cache
        /// </summary>
        /// <param name="repos">Repositories for which we want to retrieve data</param>
        /// <param name="game">The game for which these repo has data, used to get the default URL and for parsing the game versions because the format can vary</param>
        /// <param name="skipETags">True to force downloading regardless of the etags, false to skip if no changes on remote</param>
        /// <param name="downloader">The object that will do the actual downloading for us</param>
        /// <param name="user">Object for reporting messages and progress to the UI</param>
        /// <param name="userAgent">User agent string to send with the request</param>
        /// <returns>Updated if we changed any of the available modules, NoChanges if already up to date</returns>
        public UpdateResult Update(IReadOnlyCollection<Repository> repos,
                                   IGame                           game,
                                   bool                            skipETags,
                                   NetAsyncDownloader              downloader,
                                   IUser                           user,
                                   string?                         userAgent = null)
            => Update(repos, game, skipETags, downloader, user, userAgent, out _);

        /// <summary>
        /// 同 <see cref="Update(IReadOnlyCollection{Repository}, IGame, bool, NetAsyncDownloader, IUser, string?)"/>，
        /// 但允许多个仓库目标并行下载并逐源容错：单个源下载/解析失败不影响其它成功的源，
        /// 失败源列表通过 <paramref name="failedRepos"/> 返回；全部失败时仍抛 <see cref="DownloadErrorsKraken"/>。
        /// </summary>
        public UpdateResult Update(IReadOnlyCollection<Repository> repos,
                                   IGame                           game,
                                   bool                            skipETags,
                                   NetAsyncDownloader              downloader,
                                   IUser                           user,
                                   string?                         userAgent,
                                   out IReadOnlyList<Repository>   failedRepos)
        {
            failedRepos = Array.Empty<Repository>();

            // Get latest copy of the game versions data (remote build map)
            user.RaiseMessage(Properties.Resources.NetRepoUpdatingBuildMap);
            game.RefreshVersions(userAgent);

            // Check if any ETags have changed, quit if not
            user.RaiseProgress(Properties.Resources.NetRepoCheckingForUpdates, 0);
            var toUpdate = repos.DistinctBy(r => r.uri)
                                .Where(r => r.uri != null
                                            && (r.uri.IsFile
                                                || skipETags
                                                || repoDataStale(r)))
                                .ToArray();
            if (toUpdate.Length < 1)
            {
                // Update timestamp for already up to date repos
                foreach (var f in repos.Select(GetRepoDataPath))
                {
                    File.SetLastWriteTimeUtc(f, DateTime.UtcNow);
                }
                user.RaiseProgress(Properties.Resources.NetRepoAlreadyUpToDate, 100);
                user.RaiseMessage(Properties.Resources.NetRepoNoChanges);
                return UpdateResult.NoChanges;
            }

            downloader.onOneCompleted += setETag;
            var trackLock = new object();
            var completedTargets = new HashSet<NetAsyncDownloader.DownloadTarget>();
            var failedTargets = new Dictionary<NetAsyncDownloader.DownloadTarget, Exception>();
            void TrackCompletion(NetAsyncDownloader.DownloadTarget target,
                                 Exception?                        error,
                                 string?                           etag,
                                 string                            sha256)
            {
                lock (trackLock)
                {
                    if (error == null)
                    {
                        completedTargets.Add(target);
                    }
                    else
                    {
                        failedTargets[target] = error;
                    }
                }
            }
            downloader.onOneCompleted += TrackCompletion;
            try
            {
                // Download metadata（并行转发给 PCL 下载引擎，多个仓库索引同时下载）
                var targets = toUpdate.Select(r => r.uri == null
                                                   ? null
                                                   : new NetAsyncDownloader.DownloadTargetStream(r.uri))
                                      .OfType<NetAsyncDownloader.DownloadTargetStream>()
                                      .ToArray();
                Exception? batchError = null;
                try
                {
                    downloader.DownloadAndWait(targets);
                }
                catch (Exception exc) when (exc is DownloadErrorsKraken or CancelledActionKraken)
                {
                    // 部分目标成功、部分失败/超时被取消：成功的照常入库，失败的记入 failedRepos
                    batchError = exc;
                }

                var failed = new List<Repository>();
                var failedErrors = new List<KeyValuePair<NetAsyncDownloader.DownloadTarget, Exception>>();
                // Load the successful ones
                string msg = "";
                var progress = new ProgressFilesOffsetsToPercent(
                    new ProgressImmediate<int>(p => user.RaiseProgress(msg, p)),
                    targets.Select(t => t.size));
                foreach ((var repo, var target) in toUpdate.Zip(targets))
                {
                    msg = string.Format(Properties.Resources.NetRepoLoadingModulesFromRepo,
                                        repo.name);
                    bool succeeded;
                    lock (trackLock)
                    {
                        succeeded = completedTargets.Contains(target);
                    }
                    if (!succeeded)
                    {
                        failed.Add(repo);
                        Exception err;
                        lock (trackLock)
                        {
                            if (!failedTargets.TryGetValue(target, out var trackedErr))
                            {
                                trackedErr = batchError ?? new IOException($"仓库下载失败: {repo.name}");
                            }
                            err = trackedErr;
                        }
                        failedErrors.Add(new KeyValuePair<NetAsyncDownloader.DownloadTarget, Exception>(target, err));
                        log.InfoFormat("Repository download failed, skipped: {0}: {1}", repo.name, err.Message);
                        progress.NextFile();
                        continue;
                    }
                    log.InfoFormat("Loading repo stream...");
                    try
                    {
                        using (target)
                        {
                            // Load the stream, save to in memory cache
                            var repoData = repositoriesData[repo] =
                                RepositoryData.FromStream(target.contents, game, progress);
                            // Save parsed data to disk
                            log.DebugFormat("Saving data for {0} repo...", repo.name);
                            repoData.SaveTo(GetRepoDataPath(repo));
                        }
                    }
                    catch (UnsupportedKraken kraken)
                    {
                        // 单源解析失败只跳过该源，其它成功的源仍可入库
                        failed.Add(repo);
                        failedErrors.Add(new KeyValuePair<NetAsyncDownloader.DownloadTarget, Exception>(target, kraken));
                        log.InfoFormat("Repository data unsupported, skipped: {0}: {1}", repo.name, kraken.Message);
                    }
                    catch (Exception exc)
                    {
                        failed.Add(repo);
                        failedErrors.Add(new KeyValuePair<NetAsyncDownloader.DownloadTarget, Exception>(target, exc));
                        log.WarnFormat("Repository data load failed, skipped: {0}: {1}", repo.name, exc.Message);
                    }
                    progress.NextFile();
                }

                var updatedRepos = toUpdate.Except(failed).ToArray();
                failedRepos = failed;
                if (updatedRepos.Length == 0 && failedErrors.Count > 0)
                {
                    // 全部失败：沿用原有约定抛 DownloadErrorsKraken（调用方走回退/报错）
                    throw new DownloadErrorsKraken(failedErrors);
                }

                // Commit these etags to disk
                saveETags();

                // Fire an event so affected registry objects can clear their caches
                if (updatedRepos.Length > 0)
                {
                    Updated?.Invoke(updatedRepos);
                }

                return repositoriesData.Values.Any(repoData => repoData.UnsupportedSpec)
                    ? UpdateResult.OutdatedClient
                    : UpdateResult.Updated;
            }
            catch (DownloadErrorsKraken)
            {
                loadETags();
                throw;
            }
            catch (Exception exc)
            {
                foreach (var e in exc.TraverseNodes(ex => ex.InnerException)
                                     .Reverse())
                {
                    log.Error("Repository update failed", e);
                }
                // Reset etags on errors
                loadETags();
                throw;
            }
            finally
            {
                // Teardown event handlers with or without an exception
                downloader.onOneCompleted -= setETag;
                downloader.onOneCompleted -= TrackCompletion;
            }
        }

        /// <summary>
        /// Fired when repository data changes so registries can invalidate their
        /// caches of available module data
        /// </summary>
        public event Action<Repository[]>? Updated;

        #region ETags

        private void loadETags()
        {
            try
            {
                etags = JsonConvert.DeserializeObject<Dictionary<Uri, string>>(File.ReadAllText(etagsPath, Encoding.UTF8))
                        // An empty or all-null file can deserialize as null
                        ?? new Dictionary<Uri, string>();
            }
            catch
            {
                // We set etags to an empty dictionary at startup, so it won't be null
            }
        }

        private void saveETags()
        {
            var txFileMgr = new TxFileManager();
            txFileMgr.WriteAllBytes(etagsPath,
                                    Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(etags, Formatting.Indented)));
        }

        private void setETag(NetAsyncDownloader.DownloadTarget target,
                             Exception?                        error,
                             string?                           etag,
                             string                            sha256)
        {
            var url = target.urls.First();
            if (etag != null)
            {
                etags[url] = etag;
            }
            else if (etags.ContainsKey(url))
            {
                etags.Remove(url);
            }
        }

        private bool repoDataStale(Repository r)
            // URL missing
            => r.uri == null
               // No ETag on file
               || !etags.TryGetValue(r.uri, out string? etag)
               // No data on disk
               || !File.Exists(GetRepoDataPath(r))
               // Current ETag doesn't match
               || etag != Net.CurrentETag(r.uri);

        #endregion

        private RepositoryData? GetRepoData(Repository repo)
            => repositoriesData.TryGetValue(repo, out RepositoryData? data)
                ? data
                : LoadRepoData(repo, null);

        private RepositoryData? LoadRepoData(Repository repo, IProgress<int>? progress)
        {
            var path = GetRepoDataPath(repo);
            log.DebugFormat("Looking for data in {0}", path);
            var data = RepositoryData.FromJson(path, progress);
            if (data != null)
            {
                log.Debug("Found it! Adding...");
                repositoriesData.Add(repo, data);
            }
            return data;
        }

        private IEnumerable<RepositoryData> GetRepoDatas(IEnumerable<Repository>? repos)
            => repos?.OrderBy(repo => repo.priority)
                     .ThenBy(repo => repo.name)
                     .Select(GetRepoData)
                     .OfType<RepositoryData>()
               ?? Enumerable.Empty<RepositoryData>();

        private DateTime? RepoUpdateTimestamp(Repository repo)
            => FileTimestamp(GetRepoDataPath(repo));

        private static DateTime? FileTimestamp(string path)
            => File.Exists(path) ? File.GetLastWriteTime(path)
                                 : null;

        private string etagsPath => Path.Combine(reposDir, "etags.json");
        private Dictionary<Uri, string> etags = new Dictionary<Uri, string>();

        private readonly Dictionary<Repository, RepositoryData> repositoriesData =
            new Dictionary<Repository, RepositoryData>();

        private string GetRepoDataPath(Repository repo)
            => GetRepoDataPath(repo, NetFileCache.CreateURLHash(repo?.uri));

        private string GetRepoDataPath(Repository repo, string hash)
            => Directory.EnumerateFiles(reposDir)
                        .Where(path => Path.GetFileName(path).StartsWith(hash))
                        .DefaultIfEmpty(Path.Combine(reposDir, $"{hash}-{repo.name}.json"))
                        .First();

        private readonly string reposDir;
        private static readonly string defaultReposDir = Path.Combine(CKANPathUtils.AppDataPath, "repos");

        #endregion

        private static readonly ILog log = LogManager.GetLogger(typeof(RepositoryDataManager));
    }
}
