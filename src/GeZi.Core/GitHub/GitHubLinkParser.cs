using System;
using System.Text.RegularExpressions;

namespace GeZi.Core.GitHub
{
    /// <summary>
    /// GitHub 链接解析器，移植自 YunX GitHubLinkParser.kt。
    /// 优先级：DirectFile > Repository > Account（L40）。
    /// </summary>
    public static class GitHubLinkParser
    {
        // owner 命中即非仓库/账号（GitHubLinkParser.kt L77-82）。
        private static readonly string[] SpecialPaths =
        {
            "features", "topics", "trending", "collections", "events", "sponsors",
            "about", "pricing", "login", "signup", "join", "marketplace", "explore",
            "notifications", "settings", "new", "orgs", "sites", "customer-stories",
            "team", "enterprise", "readme", "contact", "security", "resources"
        };

        // raw 直链：raw.githubusercontent.com/{owner}/{repo}/{branch}/{path}（L47-50）
        private static readonly Regex RawRe = new Regex(
            @"raw\.githubusercontent\.com/([A-Za-z0-9_.\-]+)/([A-Za-z0-9_.\-]+)/[^/]+/(.+)",
            RegexOptions.Compiled);

        // release asset 直链（L53-56）
        private static readonly Regex ReleaseAssetRe = new Regex(
            @"github\.com/([A-Za-z0-9_.\-]+)/([A-Za-z0-9_.\-]+)/releases/download/[^/]+/(.+)",
            RegexOptions.Compiled);

        // github.com /raw/ 直链，302 到 raw 域（L59-62）
        private static readonly Regex GithubRawRegex = new Regex(
            @"github\.com/([A-Za-z0-9_.\-]+)/([A-Za-z0-9_.\-]+)/raw/[^/]+/(.+)",
            RegexOptions.Compiled);

        // 仓库（含 tree/blob/releases 子路径）（L65-68）
        private static readonly Regex RepoRe = new Regex(
            @"github\.com/([A-Za-z0-9_.\-]+)/([A-Za-z0-9_.\-]+)(?:/(.*))?",
            RegexOptions.Compiled);

        // 账号/组织主页（L71-74）
        private static readonly Regex AccountRe = new Regex(
            @"github\.com/([A-Za-z0-9_.\-]+)/?(?:[?#]|$)",
            RegexOptions.Compiled);

        private static readonly Regex UrlRe = new Regex(@"https?://[^\s]+", RegexOptions.Compiled);

        /// <summary>从文本中提取第一个 GitHub 链接并分类；非 GitHub 链接返回 Type=None。</summary>
        public static GitHubLink Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return None();

            string url = ExtractFirstUrl(text);
            if (url == null) return None();

            Match m;

            m = RawRe.Match(url);
            if (m.Success) return DirectFile(url, FileNameOf(m.Groups[3].Value));

            m = ReleaseAssetRe.Match(url);
            if (m.Success) return DirectFile(url, FileNameOf(m.Groups[3].Value));

            m = GithubRawRegex.Match(url);
            if (m.Success) return DirectFile(url, FileNameOf(m.Groups[3].Value));

            m = RepoRe.Match(url);
            if (m.Success)
            {
                string owner = m.Groups[1].Value;
                string repo = m.Groups[2].Value;
                string sub = CutQueryFragment(m.Groups[3].Value ?? "");
                if (!IsSpecial(owner))
                    return new GitHubLink { Type = GitHubLinkType.Repository, Owner = owner, Repo = repo, SubPath = sub, Url = url };
            }

            m = AccountRe.Match(url);
            if (m.Success)
            {
                string owner = m.Groups[1].Value;
                if (!IsSpecial(owner))
                    return new GitHubLink { Type = GitHubLinkType.Account, Owner = owner, Url = url };
            }

            return None();
        }

        /// <summary>抽取第一个 http(s) URL，并去掉尾部中英文标点/括号/引号（L44-87）。</summary>
        private static string ExtractFirstUrl(string text)
        {
            Match m = UrlRe.Match(text);
            if (!m.Success) return null;
            string url = m.Value;
            // 去尾部标点：英文标点 + 常见中文标点（，。！？；：、（）「」《》""''…——）
            return url.TrimEnd(
                ',', ';', ':', ')', ']', '}', '>', '"', '\'', '!', '?',
                '，', '。', '！', '？', '；', '：', '、', '）', '】', '」', '》', '”', '’', '…');
        }

        private static bool IsSpecial(string owner)
        {
            foreach (var p in SpecialPaths)
                if (string.Equals(p, owner, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static string CutQueryFragment(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            int i = s.IndexOfAny(new[] { '?', '#' });
            return i >= 0 ? s.Substring(0, i) : s;
        }

        /// <summary>取路径最后一段并去掉 query/fragment（fileNameOf，L130-134）。</summary>
        private static string FileNameOf(string path)
        {
            string s = CutQueryFragment(path ?? "");
            int i = s.LastIndexOf('/');
            return i >= 0 ? s.Substring(i + 1) : s;
        }

        private static GitHubLink DirectFile(string url, string fileName)
        {
            return new GitHubLink { Type = GitHubLinkType.DirectFile, Url = url, FileName = fileName };
        }

        private static GitHubLink None()
        {
            return new GitHubLink { Type = GitHubLinkType.None };
        }
    }
}
