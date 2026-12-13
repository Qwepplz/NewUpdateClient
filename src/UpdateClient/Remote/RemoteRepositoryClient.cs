using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using UpdateClient.Config;
using UpdateClient.Remote.Models;
using UpdateClient.Security;
using UpdateClient.Sync;

namespace UpdateClient.Remote
{
    internal interface IRemoteRepositoryClient
    {
        RepositoryTreeResult PrepareRepositoryTree(RepositoryTarget target, string branch, string tempDirectoryPath, RepositoryRemoteKind remoteKind);

        RepositoryTreeResult PrepareRepositoryTree(RepositoryTarget target, string tempDirectoryPath, RepositoryRemoteKind remoteKind);

        string DownloadVerifiedFileToTemporaryPath(RepositoryTarget target, string branch, TreeEntry entry, string tempDirectoryPath, RepositoryRemoteKind remoteKind);
    }

    internal sealed class RemoteRepositoryClient : IRemoteRepositoryClient, IDisposable
    {
        private enum RequestStage
        {
            Metadata,
            Tree,
            Probe,
            Download
        }

        private readonly IRepositoryUrlBuilder urlBuilder;
        private readonly IGitBlobHasher gitBlobHasher;
        private readonly HttpClient httpClient;
        private readonly int requestTimeoutMs;
        private readonly Func<string> loadToken;
        private bool tokenLoaded;
        private string githubToken;

        public RemoteRepositoryClient(IRepositoryUrlBuilder urlBuilder, IGitBlobHasher gitBlobHasher, Func<string> loadToken = null)
            : this(urlBuilder, gitBlobHasher, AppOptions.RequestTimeoutMs, loadToken)
        {
        }

        internal RemoteRepositoryClient(IRepositoryUrlBuilder urlBuilder, IGitBlobHasher gitBlobHasher,
            int requestTimeoutMs, Func<string> loadToken = null)
            : this(urlBuilder, gitBlobHasher, requestTimeoutMs, loadToken, new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
        {
        }

        internal RemoteRepositoryClient(IRepositoryUrlBuilder urlBuilder, IGitBlobHasher gitBlobHasher,
            int requestTimeoutMs, Func<string> loadToken, HttpMessageHandler handler)
        {
            if (urlBuilder == null) throw new ArgumentNullException(nameof(urlBuilder));
            if (gitBlobHasher == null) throw new ArgumentNullException(nameof(gitBlobHasher));

            this.urlBuilder = urlBuilder;
            this.gitBlobHasher = gitBlobHasher;

            if (requestTimeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(requestTimeoutMs));
            this.requestTimeoutMs = requestTimeoutMs;
            this.loadToken = loadToken;
            this.httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        public RepositoryTreeResult PrepareRepositoryTree(RepositoryTarget target, string branch, string tempDirectoryPath, RepositoryRemoteKind remoteKind)
        {
            ValidatePrepareRepositoryTreeArguments(target, branch, tempDirectoryPath);

            RepositoryTreeResult treeResult = this.GetRemoteTree(target, new[] { branch }, remoteKind);
            this.ProbeRawAccess(target, treeResult, tempDirectoryPath, remoteKind);
            return treeResult;
        }

        public RepositoryTreeResult PrepareRepositoryTree(RepositoryTarget target, string tempDirectoryPath, RepositoryRemoteKind remoteKind)
        {
            ValidateGetRemoteTreeArguments(target);
            if (string.IsNullOrWhiteSpace(tempDirectoryPath)) throw new ArgumentException("Value cannot be empty.", nameof(tempDirectoryPath));

            string defaultBranch = this.GetDefaultBranch(target, remoteKind);
            RepositoryTreeResult treeResult = this.GetRemoteTree(target, new[] { defaultBranch, "main", "master" }, remoteKind);
            this.ProbeRawAccess(target, treeResult, tempDirectoryPath, remoteKind);
            return treeResult;
        }

        public string DownloadVerifiedFileToTemporaryPath(RepositoryTarget target, string branch, TreeEntry entry, string tempDirectoryPath, RepositoryRemoteKind remoteKind)
        {
            return this.DownloadVerifiedFileToTemporaryPath(target, branch, entry, tempDirectoryPath, remoteKind, RequestStage.Download);
        }

        private string DownloadVerifiedFileToTemporaryPath(RepositoryTarget target, string branch, TreeEntry entry,
            string tempDirectoryPath, RepositoryRemoteKind remoteKind, RequestStage stage)
        {
            ValidateDownloadArguments(target, branch, entry, tempDirectoryPath);

            string url = this.urlBuilder.BuildRepositoryRawUrl(target, branch, entry.path, remoteKind);
            string tempPath = Path.Combine(tempDirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
            string path = branch + " / " + entry.path;
            string context = DescribeRequest(stage, new Uri(url).IdnHost, path, remoteKind);

            try
            {
                Directory.CreateDirectory(tempDirectoryPath);
                context = this.DownloadToFile(url, tempPath, stage, path, remoteKind);
                string actualSha = this.gitBlobHasher.ComputeForFile(tempPath);
                if (!string.Equals(actualSha, entry.sha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(context + $"Downloaded file SHA mismatch. Expected {entry.sha}, got {actualSha}.");
                }

                return tempPath;
            }
            catch (Exception exception)
            {
                this.TryDeleteFile(tempPath);
                if (exception is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException(context + "Temporary download file access failed. " + exception.Message);
                }
                throw;
            }
        }

        private string GetDefaultBranch(RepositoryTarget target, RepositoryRemoteKind remoteKind)
        {
            ValidateGetRemoteTreeArguments(target);

            try
            {
                string url = this.urlBuilder.BuildRepositoryInfoUrl(target, remoteKind);
                RemoteJsonResponse<RepoInfo> response = this.RequestJsonFromUrl<RepoInfo>(
                    url, RequestStage.Metadata, GetRepositoryName(target, remoteKind), remoteKind, out _);
                if (response.Value != null && !string.IsNullOrWhiteSpace(response.Value.default_branch))
                {
                    return response.Value.default_branch;
                }
            }
            catch (InvalidOperationException exception)
            {
                Console.WriteLine(exception.Message + " Trying common branch names.");
            }

            return "main";
        }

        private RepositoryTreeResult GetRemoteTree(RepositoryTarget target, IEnumerable<string> branchCandidates, RepositoryRemoteKind remoteKind)
        {
            ValidateGetRemoteTreeArguments(target, branchCandidates);

            var errors = new List<(string Message, bool WasAnonymousReplay)>();
            HashSet<string> seenBranches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string branch in branchCandidates)
            {
                if (string.IsNullOrWhiteSpace(branch) || !seenBranches.Add(branch))
                {
                    continue;
                }

                bool replayedAnonymously = false;
                string validationContext = null;
                try
                {
                    string url = this.urlBuilder.BuildRepositoryTreeUrl(target, branch, remoteKind);
                    string path = GetRepositoryName(target, remoteKind) + " / " + branch;
                    RemoteJsonResponse<TreeResponse> response = this.RequestJsonFromUrl<TreeResponse>(
                        url, RequestStage.Tree, path, remoteKind, out replayedAnonymously);
                    validationContext = DescribeRequest(RequestStage.Tree, new Uri(url).IdnHost, path, remoteKind);
                    TreeResponse tree = response.Value;
                    if (tree == null || tree.tree == null)
                    {
                        throw new InvalidOperationException("Repository API returned no file tree.");
                    }

                    if (tree.truncated)
                    {
                        throw new InvalidOperationException("Repository API returned a truncated tree. Refusing to continue because deletion would be unsafe.");
                    }

                    RepositoryTreeValidator.Validate(tree.tree);
                    foreach (var error in errors)
                    {
                        if (error.WasAnonymousReplay)
                        {
                            Console.WriteLine(error.Message);
                        }
                    }

                    return new RepositoryTreeResult
                    {
                        Branch = branch,
                        Source = response.Url,
                        Tree = tree.tree
                    };
                }
                catch (Exception exception)
                {
                    errors.Add((validationContext + exception.Message, replayedAnonymously));
                }
            }

            throw new InvalidOperationException(
                "Cannot read repository tree." + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(error => error.Message)));
        }

        private void ProbeRawAccess(RepositoryTarget target, RepositoryTreeResult treeResult, string tempDirectoryPath, RepositoryRemoteKind remoteKind)
        {
            if (treeResult == null) throw new ArgumentNullException(nameof(treeResult));

            TreeEntry probeEntry = treeResult.Tree
                .Where(item =>
                    item != null
                    && string.Equals(item.type, "blob", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(item.path)
                    && !SyncPolicy.IsExcludedRootFile(item.path))
                .OrderBy(item => item.size)
                .FirstOrDefault();

            if (probeEntry == null)
            {
                return;
            }

            string tempPath = null;
            try
            {
                tempPath = this.DownloadVerifiedFileToTemporaryPath(
                    target, treeResult.Branch, probeEntry, tempDirectoryPath, remoteKind, RequestStage.Probe);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempPath))
                {
                    this.TryDeleteFile(tempPath);
                }
            }
        }

        private RemoteJsonResponse<T> RequestJsonFromUrl<T>(string url, RequestStage stage, string path,
            RepositoryRemoteKind remoteKind, out bool replayedAnonymously)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("Value cannot be empty.", nameof(url));

            using HttpResponseMessage response = this.SendRequest(url, AppOptions.ApiAcceptHeader, stage, path, remoteKind, out replayedAnonymously);
            using var content = new MemoryStream();
            string context = DescribeRequest(stage, GetResponseHost(response, new Uri(url)), path, remoteKind);
            this.CopyWithIdleTimeout(response, content, context);
            content.Position = 0;
            using var reader = new StreamReader(content, Encoding.UTF8);
            try
            {
                T value = JsonSerializer.Deserialize<T>(reader.ReadToEnd(), CreateJsonOptions());
                return new RemoteJsonResponse<T> { Url = url, Value = value };
            }
            catch (JsonException)
            {
                throw new InvalidOperationException(context + "Invalid repository API response.");
            }
        }

        private string DownloadToFile(string url, string destination, RequestStage stage, string path, RepositoryRemoteKind remoteKind)
        {
            using (HttpResponseMessage response = this.SendRequest(url, AppOptions.BinaryAcceptHeader, stage, path, remoteKind, out _))
            using (FileStream fileStream = File.Open(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                string context = DescribeRequest(stage, GetResponseHost(response, new Uri(url)), path, remoteKind);
                this.CopyWithIdleTimeout(response, fileStream, context);
                return context;
            }
        }

        private HttpResponseMessage SendRequest(string url, string accept, RequestStage stage, string path,
            RepositoryRemoteKind remoteKind, out bool replayedAnonymously)
        {
            replayedAnonymously = false;
            var uri = new Uri(url);
            string context = DescribeRequest(stage, uri.IdnHost, path, remoteKind);
            string token = this.GetRequestToken(uri, stage, remoteKind);
            HttpResponseMessage response = this.SendGet(uri, accept, context, token, out bool authenticated);

            if (authenticated && response.StatusCode is HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                using (response)
                {
                    this.githubToken = null;
                    Console.WriteLine(DescribeHttpFailure(response, stage, GetResponseHost(response, uri), path, remoteKind, authenticated));
                    Console.WriteLine("Falling back to anonymous access.");
                }
                replayedAnonymously = true;
                response = this.SendGet(uri, accept, context, null, out authenticated);
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            using (response)
            {
                throw new InvalidOperationException(
                    DescribeHttpFailure(response, stage, GetResponseHost(response, uri), path, remoteKind, authenticated));
            }
        }

        private string GetRequestToken(Uri uri, RequestStage stage, RepositoryRemoteKind remoteKind)
        {
            if (remoteKind != RepositoryRemoteKind.Github || stage is not (RequestStage.Metadata or RequestStage.Tree)
                || uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.IdnHost, "api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!this.tokenLoaded)
            {
                this.githubToken = this.loadToken?.Invoke();
                this.tokenLoaded = true;
                Console.WriteLine(this.githubToken == null ? "GitHub authentication: Anonymous" : "GitHub authentication: Token");
            }

            return this.githubToken;
        }

        private HttpResponseMessage SendGet(Uri uri, string accept, string context, string token, out bool authenticated)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var timeout = new CancellationTokenSource(this.requestTimeoutMs);
            request.Headers.TryAddWithoutValidation("User-Agent", AppOptions.RemoteUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            if (token != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            try
            {
                HttpResponseMessage response = this.httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .GetAwaiter().GetResult();
                HttpRequestMessage effectiveRequest = response.RequestMessage ?? request;
                authenticated = token != null && effectiveRequest.RequestUri == uri
                    && effectiveRequest.Headers.Authorization?.Parameter == token;
                return response;
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException(context + "Request headers timed out.");
            }
            catch (HttpRequestException exception)
            {
                throw new InvalidOperationException(context + DescribeTransportFailure(exception.HttpRequestError));
            }
        }

        private static string DescribeRequest(RequestStage stage, string host, string path, RepositoryRemoteKind remoteKind)
        {
            string source = remoteKind == RepositoryRemoteKind.Github ? "GitHub" : "Gitee";
            string description = stage switch
            {
                RequestStage.Metadata => "Repository metadata",
                RequestStage.Tree => "Repository tree",
                RequestStage.Probe => "Download probe",
                _ => "File download"
            };
            return source + " | " + description + " | " + host + " | " + path + " | ";
        }

        private static string DescribeHttpFailure(HttpResponseMessage response, RequestStage stage, string host, string path,
            RepositoryRemoteKind remoteKind, bool authenticated)
        {
            string status = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => authenticated ? "Unauthorized (credentials rejected)" : "Unauthorized",
                HttpStatusCode.Forbidden => "Forbidden (access denied)",
                HttpStatusCode.NotFound => "Not Found",
                HttpStatusCode.TooManyRequests => "Too Many Requests",
                HttpStatusCode.InternalServerError => "Internal Server Error",
                HttpStatusCode.BadGateway => "Bad Gateway",
                HttpStatusCode.ServiceUnavailable => "Service Unavailable",
                HttpStatusCode.GatewayTimeout => "Gateway Timeout",
                _ => response.StatusCode.ToString()
            };
            string description = DescribeRequest(stage, host, path, remoteKind) + $"HTTP {(int)response.StatusCode} {status}";
            if (response.StatusCode != HttpStatusCode.Forbidden && response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return description;
            }

            long? remaining = ReadRateLimitNumber(response, "X-RateLimit-Remaining");
            var retryAfter = response.Headers.RetryAfter;
            if (response.StatusCode == HttpStatusCode.Forbidden && remaining != 0 && retryAfter == null)
            {
                return authenticated ? description + ". Token permissions may be insufficient." : description;
            }

            var details = new List<string> { remaining == 0 ? "rate limit exhausted" : "rate limited" };
            long? limit = ReadRateLimitNumber(response, "X-RateLimit-Limit");
            if (remaining.HasValue && limit.HasValue)
            {
                details.Add(FormattableString.Invariant($"remaining: {remaining}/{limit}"));
            }
            else if (remaining.HasValue)
            {
                details.Add(FormattableString.Invariant($"remaining: {remaining}"));
            }
            else if (limit.HasValue)
            {
                details.Add(FormattableString.Invariant($"limit: {limit}"));
            }

            long? reset = ReadRateLimitNumber(response, "X-RateLimit-Reset");
            if (reset is >= 0 and <= 253402300799)
            {
                details.Add("reset: " + FormatUtc(DateTimeOffset.FromUnixTimeSeconds(reset.Value)));
            }
            if (retryAfter?.Delta is TimeSpan delay && delay >= TimeSpan.Zero)
            {
                details.Add(FormattableString.Invariant($"Retry-After: {delay.TotalSeconds:0} seconds"));
            }
            else if (retryAfter?.Date is DateTimeOffset date)
            {
                details.Add("Retry-After: " + FormatUtc(date));
            }

            return description + " (" + string.Join(", ", details) + ")";
        }

        private static long? ReadRateLimitNumber(HttpResponseMessage response, string name)
        {
            return response.Headers.TryGetValues(name, out IEnumerable<string> values)
                && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                ? value : null;
        }

        private static string FormatUtc(DateTimeOffset date)
        {
            return date.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        }

        private static string GetResponseHost(HttpResponseMessage response, Uri originalUri)
        {
            return (response.RequestMessage?.RequestUri ?? originalUri).IdnHost;
        }

        private static string GetRepositoryName(RepositoryTarget target, RepositoryRemoteKind remoteKind)
        {
            return remoteKind == RepositoryRemoteKind.Github
                ? target.GithubOwner + "/" + target.GithubRepo
                : target.MirrorOwner + "/" + target.MirrorRepo;
        }

        private static string DescribeTransportFailure(HttpRequestError error)
        {
            return error switch
            {
                HttpRequestError.NameResolutionError => "DNS resolution failed.",
                HttpRequestError.SecureConnectionError => "TLS connection failed.",
                HttpRequestError.ConnectionError => "Connection failed.",
                _ => "HTTP transport failed."
            };
        }

        private void CopyWithIdleTimeout(HttpResponseMessage response, Stream destination, string context)
        {
            using Stream source = response.Content.ReadAsStream();
            byte[] buffer = new byte[81920];
            while (true)
            {
                int read;
                using (var timeout = new CancellationTokenSource(this.requestTimeoutMs))
                {
                    try
                    {
                        read = source.ReadAsync(buffer.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        throw new InvalidOperationException(context + "Response body read timed out.");
                    }
                    catch (HttpIOException exception)
                    {
                        throw new InvalidOperationException(context + DescribeTransportFailure(exception.HttpRequestError));
                    }
                    catch (InvalidDataException)
                    {
                        throw new InvalidOperationException(context + "Invalid compressed response body.");
                    }
                    catch (IOException)
                    {
                        throw new InvalidOperationException(context + "Connection failed while reading the response body.");
                    }
                }
                if (read == 0) return;
                destination.Write(buffer, 0, read);
            }
        }

        public void Dispose()
        {
            this.httpClient.Dispose();
        }

        private static void ValidatePrepareRepositoryTreeArguments(RepositoryTarget target, string branch, string tempDirectoryPath)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (string.IsNullOrWhiteSpace(branch)) throw new ArgumentException("Value cannot be empty.", nameof(branch));
            if (string.IsNullOrWhiteSpace(tempDirectoryPath)) throw new ArgumentException("Value cannot be empty.", nameof(tempDirectoryPath));
        }

        private static void ValidateDownloadArguments(RepositoryTarget target, string branch, TreeEntry entry, string tempDirectoryPath)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (string.IsNullOrWhiteSpace(branch)) throw new ArgumentException("Value cannot be empty.", nameof(branch));
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (string.IsNullOrWhiteSpace(tempDirectoryPath)) throw new ArgumentException("Value cannot be empty.", nameof(tempDirectoryPath));
            if (!string.Equals(entry.type, "blob", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Only blob entries can be downloaded.");
        }

        private static void ValidateGetRemoteTreeArguments(RepositoryTarget target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
        }

        private static void ValidateGetRemoteTreeArguments(RepositoryTarget target, IEnumerable<string> branchCandidates)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (branchCandidates == null) throw new ArgumentNullException(nameof(branchCandidates));
        }

        private static JsonSerializerOptions CreateJsonOptions()
        {
            return new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                MaxDepth = 256,
                WriteIndented = true
            };
        }

        private void TryDeleteFile(string path)
        {
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch
            {
            }
        }
    }
}
