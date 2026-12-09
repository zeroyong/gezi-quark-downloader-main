using System;
using System.Text;

namespace GeZi.Core.GitHub
{
    /// <summary>
    /// GitHub 下载 URL 拼接器（移植自 ResolveViewModel.kt L1813-1829 与 UpdateChecker.kt L53-56）。
    /// </summary>
    public static class GitHubUrlBuilder
    {
        /// <summary>
        /// gh-proxy 镜像前缀。2026-12-04 从 cdn.gh-proxy.org 换成 gh-proxy.org：
        /// 实测同一 21MB 文件无 cdn 前缀快约 1.7 倍（26s vs 45s）。
        /// 两个域名都不支持 Range（返回 200 非 206），所以分片在代理上本来就没用，
        /// 换域名是零风险提速。
        /// </summary>
        public const string DefaultMirrorPrefix = "https://gh-proxy.org/";

        /// <summary>
        /// 镜像 URL = 前缀 + 原始 GitHub 直链（原样拼接，不做路径改写）。
        /// 镜像作主 URL、原始直链作 fallback。
        /// </summary>
        public static string MirrorUrl(string url, string prefix = DefaultMirrorPrefix)
        {
            return (prefix ?? DefaultMirrorPrefix) + url;
        }

        /// <summary>
        /// raw 文件直链：raw.githubusercontent.com/{owner}/{repo}/{branch}/{path}，
        /// path 逐段 URL 编码、保留 '/'（文件名含 #/?/空格/中文时不会被截断）。
        /// </summary>
        public static string RawFileUrl(string owner, string repo, string branch, string path)
        {
            var sb = new StringBuilder("https://raw.githubusercontent.com/");
            sb.Append(owner).Append('/').Append(repo).Append('/').Append(branch).Append('/');
            foreach (string seg in (path ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                sb.Append(Uri.EscapeUriString(seg)).Append('/');
            if (sb[sb.Length - 1] == '/') sb.Length -= 1;
            return sb.ToString();
        }

        /// <summary>整仓 ZIP：codeload.github.com/{owner}/{repo}/zip/refs/heads/{branch}。</summary>
        public static string ZipUrl(string owner, string repo, string branch)
        {
            return string.Format("https://codeload.github.com/{0}/{1}/zip/refs/heads/{2}", owner, repo, branch);
        }
    }
}
