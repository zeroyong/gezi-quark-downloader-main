using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace GeZi.Core.GitHub
{
    /// <summary>
    /// GitHub REST API 客户端（移植自 YunX GitHubApi.kt 的最小集合：getRepo/getReleases/latest）。
    /// 所有失败返回 null 不抛异常；成功缓存 TTL 10 分钟，失败 TTL 1 分钟。
    /// </summary>
    public static class GitHubApiClient
    {
        // UseProxy=false：绕过系统代理，避免 GUI 环境下代理不通导致永久挂起（与 WenxiSearchClient 同规则）。
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null,
        });

        static GitHubApiClient()
        {
            // 60s：releases 首页可达 2MB+，直连 GitHub 时 15s 可能不够（实测 TaskCanceledException）。
            Client.Timeout = TimeSpan.FromSeconds(60);
            // .NET Framework 4.8 硬规则：显式启用 TLS 1.2，否则可能报「未能创建 SSL/TLS 安全通道」。
            try
            {
                System.Net.ServicePointManager.SecurityProtocol =
                    System.Net.SecurityProtocolType.Tls12
                    | System.Net.SecurityProtocolType.Tls11
                    | System.Net.SecurityProtocolType.Tls;
            }
            catch { }
        }

        /// <summary>可选 PAT，仅用于提升限额（匿名 60/h，认证 5000/h）；非空时带 Bearer 头。</summary>
        public static string GitHubToken { get; set; }

        /// <summary>上一次请求是否返回 401（无效 Token 会让所有请求 401，上层应清除 Token）。</summary>
        public static bool LastWasUnauthorized { get; private set; }

        /// <summary>最近一次失败的内部异常（诊断用；成功或缓存命中时为 null）。</summary>
        public static string LastError { get; private set; }

        private sealed class CacheEntry
        {
            public object Value;
            public DateTime ExpiresAt;
        }

        private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
            new ConcurrentDictionary<string, CacheEntry>();

        // ---------- 公开 API ----------

        public static GitHubRepo GetRepoAsync(string owner, string repo)
        {
            return Fetch<GitHubRepo>(string.Format("repos/{0}/{1}", owner, repo));
        }

        public static List<GitHubRelease> GetReleasesAsync(string owner, string repo, int page = 1)
        {
            return Fetch<List<GitHubRelease>>(
                string.Format("repos/{0}/{1}/releases?per_page=100&page={2}", owner, repo, page));
        }

        public static GitHubRelease GetLatestReleaseAsync(string owner, string repo)
        {
            return Fetch<GitHubRelease>(string.Format("repos/{0}/{1}/releases/latest", owner, repo));
        }

        /// <summary>
        /// 按 tag 精确取单个 Release（API：GET /repos/{owner}/{repo}/releases/tags/{tag}）。
        /// tag 不存在（404）或网络失败返回 null。缓存 key 含 tag，天然互不干扰。
        /// </summary>
        public static GitHubRelease GetReleaseByTagAsync(string owner, string repo, string tag)
        {
            // tag 会拼进 URL 路径段，做一次转义防止 tag 里出现特殊字符破坏路径。
            return Fetch<GitHubRelease>(string.Format("repos/{0}/{1}/releases/tags/{2}",
                owner, repo, Uri.EscapeDataString(tag ?? "")));
        }

        /// <summary>
        /// 取仓库的 git tree（浏览源码树用）。走单层树，不加 ?recursive=1 —— 与
        /// YunX GitHubApi.kt:72 一致，避免整仓递归把匿名 60/h 限额打爆。
        /// sha 可为分支名（如 "master"）、tag 或 commit sha。失败返回 null。
        /// </summary>
        public static List<GitHubTreeEntry> GetTreeAsync(string owner, string repo, string sha)
        {
            return Fetch<List<GitHubTreeEntry>>(string.Format("repos/{0}/{1}/git/trees/{2}", owner, repo, sha));
        }

        /// <summary>
        /// 把 release 的 zipball_url 转成可直接下载的 codeload ZIP 地址（tag 版，与 GitHubUrlBuilder.ZipUrl 同款但用 refs/tags）。
        /// api.github.com 的 zipball 需要 Token 或会 302，不适合直下；codeload 地址可直接下。
        /// <paramref name="zipballUrl"/> 仅用于判空（release 没提供 Source code 时返回 null）。
        /// </summary>
        public static string ReleaseSourceUrl(string zipballUrl, string owner, string repo, string tag)
        {
            if (string.IsNullOrEmpty(zipballUrl)) return null;
            return string.Format("https://codeload.github.com/{0}/{1}/zip/refs/tags/{2}", owner, repo, tag);
        }

        /// <summary>同上，tarball=true 返回 tar.gz 地址（Source code (tar.gz)）。</summary>
        public static string ReleaseSourceUrl(string zipballUrl, string owner, string repo, string tag, bool tarball)
        {
            if (string.IsNullOrEmpty(zipballUrl)) return null;
            return tarball
                ? string.Format("https://codeload.github.com/{0}/{1}/tar.gz/refs/tags/{2}", owner, repo, tag)
                : string.Format("https://codeload.github.com/{0}/{1}/zip/refs/tags/{2}", owner, repo, tag);
        }

        /// <summary>
        /// 取仓库 README 的纯 Markdown 原文（供 UI 在仓库详情下方展示）。
        /// <para>主路径：GET /repos/{owner}/{repo}/readme，Accept: application/vnd.github.raw
        /// → 返回纯文本而非 base64 JSON。</para>
        /// <para>兜底：raw.githubusercontent.com/{owner}/{repo}/{branch}/README.md。
        /// 两条路径都走 gh-proxy 镜像重试；失败返回 null 不抛异常。</para>
        /// <para>缓存：≤128KB 缓存 10 分钟（YunX GitHubApi.kt:217 约束），更大的不缓存。</para>
        /// </summary>
        public static string GetReadmeAsync(string owner, string repo, string branch)
        {
            string key = "readme|" + owner + "/" + repo + "/" + (branch ?? "");
            CacheEntry entry;
            if (Cache.TryGetValue(key, out entry) && DateTime.UtcNow < entry.ExpiresAt)
            {
                LastWasUnauthorized = false;
                return (string)entry.Value; // 失败不缓存，这里只会是成功值或 null。
            }

            // 主路径：API 的 readme 端点（Accept: raw → 纯 Markdown），失败走镜像重试。
            string apiUrl = string.Format("https://api.github.com/repos/{0}/{1}/readme", owner, repo);
            string result = RequestTextOnce(apiUrl, "application/vnd.github.raw");
            if (result == null)
                result = RequestTextOnce("https://cdn.gh-proxy.org/" + apiUrl, "application/vnd.github.raw");

            // 兜底：raw 域的 README.md（raw 域对公共仓库不依赖 Token），同样走镜像重试。
            if (result == null && !string.IsNullOrEmpty(branch))
            {
                string rawUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}/README.md",
                    owner, repo, branch);
                result = RequestTextOnce(rawUrl, null);
                if (result == null)
                    result = RequestTextOnce("https://cdn.gh-proxy.org/" + rawUrl, null);
            }

            // >128KB 不缓存（YunX 约束）：大 README 每次都重新取，避免缓存膨胀。
            if (result != null && result.Length <= 128 * 1024)
                Cache[key] = new CacheEntry { Value = result, ExpiresAt = DateTime.UtcNow.AddMinutes(10) };

            return result;
        }

        /// <summary>清空缓存（如 Token 变更或用户手动刷新）。</summary>
        public static void ClearCache()
        {
            Cache.Clear();
        }

        // ---------- 内部 ----------

        private static T Fetch<T>(string apiPath)
        {
            string key = typeof(T).Name + "|" + apiPath;
            CacheEntry entry;
            if (Cache.TryGetValue(key, out entry) && DateTime.UtcNow < entry.ExpiresAt)
            {
                LastWasUnauthorized = false;
                return (T)entry.Value; // 失败缓存里 Value 可能为 null。
            }

            T result = Request<T>(apiPath);
            Cache[key] = new CacheEntry
            {
                Value = result,
                ExpiresAt = DateTime.UtcNow.AddMinutes(result == null ? 1 : 10),
            };
            return result;
        }

        private static T Request<T>(string apiPath)
        {
            string url = "https://api.github.com/" + apiPath;
            // 直连失败（超时/网络/限流）→ 自动走 gh-proxy 镜像重试一次（镜像对 api.github.com 同样有效）。
            T first = RequestOnce<T>(url);
            if (first != null) return first;
            if (LastWasUnauthorized) return default(T); // Token 无效换镜像也没用。
            string mirror = "https://cdn.gh-proxy.org/" + url;
            return RequestOnce<T>(mirror);
        }

        private static T RequestOnce<T>(string url)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    // GitHub 强制要求非空 UA，否则 403。
                    req.Headers.UserAgent.ParseAdd("GeZi");
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                    if (!string.IsNullOrEmpty(GitHubToken))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GitHubToken);

                    using (HttpResponseMessage resp = Client.SendAsync(req).GetAwaiter().GetResult())
                    {
                        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                        {
                            LastWasUnauthorized = true;
                            return default(T);
                        }
                        LastWasUnauthorized = false;
                        if (!resp.IsSuccessStatusCode) return default(T);

                        string body = resp.Content == null ? null
                            : resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (string.IsNullOrEmpty(body)) { LastError = "empty body"; return default(T); }

                        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                        var mapped = Map<T>(serializer.DeserializeObject(body));
                        LastError = null;
                        return mapped;
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message
                    + (ex.InnerException != null ? " | inner: " + ex.InnerException.Message : "");
                LastWasUnauthorized = false;
                return default(T); // 网络/解析失败一律 null，不抛异常。
            }
        }

        /// <summary>纯文本 GET（README 用）：复用同一 Client/UA/Token/401 处理，不反序列化 JSON。</summary>
        private static string RequestTextOnce(string url, string accept)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.UserAgent.ParseAdd("GeZi");
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept ?? "text/plain"));
                    if (!string.IsNullOrEmpty(GitHubToken))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GitHubToken);

                    using (HttpResponseMessage resp = Client.SendAsync(req).GetAwaiter().GetResult())
                    {
                        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                        {
                            LastWasUnauthorized = true;
                            return null;
                        }
                        LastWasUnauthorized = false;
                        if (!resp.IsSuccessStatusCode) return null;

                        string body = resp.Content == null ? null
                            : resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (string.IsNullOrEmpty(body)) { LastError = "empty body"; return null; }
                        LastError = null;
                        return body;
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message
                    + (ex.InnerException != null ? " | inner: " + ex.InnerException.Message : "");
                LastWasUnauthorized = false;
                return null; // 失败返回 null，不抛异常。
            }
        }

        // JavaScriptSerializer 不做 snake_case → PascalCase 映射，手动转。
        private static T Map<T>(object data)
        {
            // T 可能是 Dictionary 形态（单个 repo/release）也可能是 List 形态（releases 数组），
            // 不能按 data 的形态提前 return —— releases 是 object[]，as Dictionary 会是 null。
            if (typeof(T) == typeof(GitHubRepo))
            {
                var dict = data as Dictionary<string, object>;
                if (dict == null) return default(T);
                return (T)(object)new GitHubRepo
                {
                    Name = AsString(Get(dict, "name")),
                    FullName = AsString(Get(dict, "full_name")),
                    Description = AsString(Get(dict, "description")),
                    DefaultBranch = AsString(Get(dict, "default_branch")),
                    UpdatedAt = AsString(Get(dict, "updated_at")),
                };
            }

            if (typeof(T) == typeof(GitHubRelease))
            {
                var rd = data as Dictionary<string, object>;
                if (rd == null) return default(T);
                return (T)(object)ToRelease(rd);
            }

            if (typeof(T) == typeof(List<GitHubRelease>))
            {
                var list = data as object[];
                var result = new List<GitHubRelease>();
                if (list != null)
                    foreach (var item in list)
                    {
                        var d = item as Dictionary<string, object>;
                        if (d != null) result.Add(ToRelease(d));
                    }
                return (T)(object)result;
            }

            if (typeof(T) == typeof(List<GitHubTreeEntry>))
            {
                // GET /git/trees/{sha} 返回 { "tree": [ {path,type,sha,size}, ... ] }，
                // 需先取出 "tree" 数组再逐项映射（不是顶层数组）。
                var root = data as Dictionary<string, object>;
                var result = new List<GitHubTreeEntry>();
                var list = root == null ? null : Get(root, "tree") as object[];
                if (list != null)
                    foreach (var item in list)
                    {
                        var d = item as Dictionary<string, object>;
                        if (d == null) continue;
                        result.Add(new GitHubTreeEntry
                        {
                            path = AsString(Get(d, "path")),
                            type = AsString(Get(d, "type")),
                            sha = AsString(Get(d, "sha")),
                            size = AsLong(Get(d, "size")),
                        });
                    }
                return (T)(object)result;
            }

            return default(T);
        }

        private static GitHubRelease ToRelease(Dictionary<string, object> d)
        {
            var assets = new List<GitHubAsset>();
            var rawAssets = Get(d, "assets") as object[];
            if (rawAssets != null)
                foreach (var a in rawAssets)
                {
                    var ad = a as Dictionary<string, object>;
                    if (ad == null) continue;
                    assets.Add(new GitHubAsset
                    {
                        Name = AsString(Get(ad, "name")),
                        // 契约第 4 条：直接用 browser_download_url，不改拼 api 端点。
                        DownloadUrl = AsString(Get(ad, "browser_download_url")),
                        Size = AsLong(Get(ad, "size")),
                        ContentType = AsString(Get(ad, "content_type")),
                        UpdatedAt = AsString(Get(ad, "updated_at")),
                    });
                }
            return new GitHubRelease
            {
                TagName = AsString(Get(d, "tag_name")),
                Name = AsString(Get(d, "name")),
                PublishedAt = AsString(Get(d, "published_at")),
                Prerelease = AsBool(Get(d, "prerelease")),
                Assets = assets,
                // GitHub 自动生成的 Source code (zip/tar.gz) 不在 assets 里，在 release 对象的这两个字段。
                ZipballUrl = AsString(Get(d, "zipball_url")),
                TarballUrl = AsString(Get(d, "tarball_url")),
            };
        }

        private static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        private static string AsString(object o)
        {
            if (o == null) return null;
            var s = o as string;
            return s ?? o.ToString();
        }

        private static long AsLong(object o)
        {
            if (o is long) return (long)o;
            try { return Convert.ToInt64(o); }
            catch { return 0; }
        }

        private static bool AsBool(object o)
        {
            if (o is bool) return (bool)o;
            var s = o as string;
            return s != null && string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
        }
    }
}
