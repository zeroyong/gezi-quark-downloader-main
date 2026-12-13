using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GeZi.Core.GitHub;

namespace GeZi
{
    /// <summary>
    /// MainWindow 的 GitHub 下载接入层（partial，2026-12 新增）。
    ///
    /// <para>【设计】在 <see cref="MainWindow.OnParseClick"/> 的最前面拦截 GitHub 链接：
    /// Core 层（GeZi.Core.GitHub）解析出 file / repo / account 三种类型 ——</para>
    /// <list type="bullet">
    /// <item>file（raw / release asset 直链）→ 拼镜像前缀后直接入队下载；</item>
    /// <item>repo（仓库链接）→ <b>铺进主窗口文件列表</b>（2026-12-13 按用户反馈改造，
    ///     不再自动批量入队）：第一级列出 releases（目录行），进入某 release
    ///     看附件，勾选后走现有「下载选中」；</item>
    /// <item>account / 非 GitHub 链接 → 不拦截，返回 false 走原夸克/UC 解析流程。</item>
    /// </list>
    /// <para>【为什么绝不 fallback 到网盘解析】github.com 链接拿去解析夸克必报
    /// 「分享不存在」，所以 GitHub 链接要么在这里处理完，要么明确报错，绝不放行。</para>
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>
        /// 解析入口的 GitHub 拦截桥。返回 true = 已按 GitHub 链接处理（或已提示失败），
        /// 调用方（OnParseClick）直接 return；返回 false = 与 GitHub 无关，走原解析流程。
        /// </summary>
        internal bool HandleGitHubParse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            GitHubLink link;
            try { link = GitHubLinkParser.Parse(text); }
            catch { return false; }   // 解析器自身出错绝不挡住原流程

            // None / Account 都不拦：账号主页对下载无意义，交给原流程给出"不是分享链接"的提示。
            if (link == null || link.Type == GitHubLinkType.None || link.Type == GitHubLinkType.Account)
                return false;

            if (link.Type == GitHubLinkType.DirectFile)
            {
                // 【file 直链】release asset / raw 直链：拼镜像前缀后直接入队。
                // ProviderId 留空字符串：仅是任务的"无网盘 provider"标记，
                // StartDownloadFromItems → RefreshLinkAsync 在 Fid 为空时直接 return null
                //（见 MainWindow.xaml.cs RefreshLinkAsync 开头的 Fid 判空），
                // 永远不会拿空 ProviderId 去调夸克/UC 取链。
                string fileName = string.IsNullOrEmpty(link.FileName) ? FileNameFromUrl(link.Url) : link.FileName;
                var item = new DownloadItem
                {
                    Name = fileName,
                    Url = GitHubUrlBuilder.MirrorUrl(link.Url, _settings.GitHubMirrorPrefix),
                    Size = 0,               // 直链无预知大小，交给下载器自己探测
                    FromShare = false,      // 不走"分享免转存"取链
                    ProviderId = "",        // 空 = 不属于任何网盘 provider
                };
                Log("[GitHub] 直链入队：" + item.Name);
                StartDownloadFromItems(new List<DownloadItem> { item });
                return true;
            }

            // 【repo 链接】拉 Release 属于网络操作，放后台跑，避免卡 UI 线程。
            // releases/tag/{tag} 链接把 tag 传下去：直接落到该 release 的附件层。
            string sub = link.SubPath ?? "";
            string preTag = null;
            if (sub.StartsWith("releases/tag/", StringComparison.OrdinalIgnoreCase))
                preTag = sub.Substring("releases/tag/".Length);

            // 【2026-12-03 用户反馈】「复制其他GitHub仓库地址，你的分享链接不会自动更新
            // 还有重启后 对应GitHub地址 也是空的 修复 虽然会自动解析」。
            //
            // 【真因】HandleGitHubParse 只管解析与铺列表，**从来没把链接回填到输入框**。
            // 剪贴板自动识别、启动自动恢复走的都是这条路 → 列表显示了仓库内容，
            // 但输入框空着，用户以为"没识别"。夸克/UC 那边是 FillAndParse 里
            // `LinkBox.Text = url`（MainWindow.xaml.cs:3643）负责回填的。
            // 【修法】在这里补一次回填（用**仓库主地址**，与历史记录去重口径一致）。
            try
            {
                if (LinkBox != null)
                    LinkBox.Text = "https://github.com/" + link.Owner + "/" + link.Repo;
            }
            catch { }

            _ = GhOpenRepoAsync(link, preTag);
            return true;
        }

        // ====================================================================
        //  主窗口文件列表接入（2026-12-13）：releases/assets 复用夸克列表样式
        //
        //  【导航方案】复用现有导航三件套 _fidStack/_pathList/_curFid（契约定稿）：
        //  进入 release 与夸克 EnterFolder 完全同构（Push + 改 _curFid + _pathList.Add），
        //  a 后退 / e 前进 / 面包屑跳转 / 列表行渲染 / 勾选全部免改。
        //  【零网络导航】进列表前把 releases（根层）与每个 release 的 assets 层
        //  预填进 _dirCache（releases API 响应自带 assets 数组，无额外请求），
        //  LoadDirAsync 走缓存命中路径 —— 不发任何夸克接口请求。
        // ====================================================================

        /// <summary>GitHub 列表模式是否激活（当前文件列表正展示 GitHub releases/assets）。</summary>
        private bool _ghActive;

        /// <summary>当前 GitHub 仓库 owner/name（下载落盘子目录用，离开模式时清空）。</summary>
        private string _ghOwner;
        private string _ghRepo;

        /// <summary>当前 GitHub 仓库默认分支（源码 raw / zip 直链用）。</summary>
        private string _ghBranch = "main";

        /// <summary>
        /// 下载落盘的相对目录 = "owner/repo"（2026-12-13 用户需求：按仓库名分文件夹，
        /// 避免 GitHub 附件散落在下载根目录）。CleanRelDir 按 / 与 \ 拆段逐段清洗，
        /// 多级子目录天然支持；路径冲突交给现有下载引擎的 UniquePath 处理。
        /// </summary>
        private string GhRelDir()
        {
            if (string.IsNullOrEmpty(_ghOwner) || string.IsNullOrEmpty(_ghRepo)) return "";
            return _ghOwner + "/" + _ghRepo;
        }

        /// <summary>当前 GitHub 模式下的 release 列表（根层与各层缓存的数据源）。</summary>
        private List<GitHubRelease> _ghReleases = new List<GitHubRelease>();

        /// <summary>release 层的 fid 前缀（与夸克 fid 空间隔离，肉眼可辨）。</summary>
        private static string GhReleaseFid(string tag) { return "ghr:" + (tag ?? ""); }

        /// <summary>
        /// repo 链接入口：拉第一页 releases 后铺进主窗口文件列表。
        /// <paramref name="preselectTag"/> 非空（releases/tag/{tag} 链接）时直接落到该
        /// release 的附件层，跳过第一级。
        /// </summary>
        private async Task GhOpenRepoAsync(GitHubLink link, string preselectTag)
        {
            long t0 = BusyClock();
            if (!BeginBusy(ParseBtn, "GitHub 解析中")) return;
            SetBusy(true);
            try
            {
                // 【2026-12-14】先拿 repo 元数据（default_branch）：源码浏览需要它
                // 拼 raw / zip 直链；失败兜底 "main"，不影响 releases 展示。
                GitHubRepo repo = await Task.Run(() =>
                    GitHubApiClient.GetRepoAsync(link.Owner, link.Repo));
                string branch = repo != null && !string.IsNullOrEmpty(repo.DefaultBranch)
                    ? repo.DefaultBranch : "main";

                // Core 的 GetReleasesAsync 是同步实现（返回 List 而非 Task），
                // 用 Task.Run 包一层，让它在线程池上跑，UI 不卡。
                List<GitHubRelease> releases = await Task.Run(() =>
                    GitHubApiClient.GetReleasesAsync(link.Owner, link.Repo, 1));

                // releases 拉失败仍可浏览源码（只在 preselectTag 时必须要有 release）。
                if (releases == null)
                {
                    releases = new List<GitHubRelease>();
                    if (!string.IsNullOrEmpty(preselectTag))
                    {
                        string why = GitHubApiClient.LastWasUnauthorized
                            ? "Token 无效（401），请检查 GitHub Token"
                            : "请求失败（rate limit 或网络问题）";
                        Log("[GitHub] 获取 Release 失败：" + link.Owner + "/" + link.Repo + " — " + why);
                        ShowDownloadHint("GitHub 解析失败：" + why + "。可在稍后重试，或配置 Token 提升限额。");
                        return;
                    }
                    Log("[GitHub] Release 列表不可用，仅展示源码目录。");
                }

                _ghReleases = releases;
                _ghBranch = branch;

                // ---- 与夸克解析同构的复位：全新浏览上下文 ----
                _ghActive = true;
                _ghOwner = link.Owner;
                _ghRepo = link.Repo;
                ResetNav();
                _dirCache.Clear();
                _shareStartFid = "0";                       // OnUp 的"分享根"特判按根处理
                _shareRootName = link.Owner + "/" + link.Repo;   // 面包屑根层显示 owner/repo

                // ---- 根层（fid "0"）= YunX 式两个并列目录行：代码 + Releases ----
                var rootItems = new List<ShareFileItem>();
                var codeDir = new ShareFileItem
                {
                    Fid = "ghs:" + branch,
                    Name = "代码",
                    IsDir = true,
                };
                codeDir.DirSizeFailed = true;    // 大小列显示「—」，不显示"计算中…"
                ShareFileItem.ApplyIcon(codeDir);
                rootItems.Add(codeDir);

                var releasesDir = new ShareFileItem
                {
                    Fid = "ghr:releases",        // 与 GhReleaseFid 同前缀，走 ghr: 恢复分支
                    Name = "Releases",
                    IsDir = true,
                };
                releasesDir.DirSizeFailed = true;
                ShareFileItem.ApplyIcon(releasesDir);
                rootItems.Add(releasesDir);

                _dirCache[DirCacheKey("0")] = new DirCacheEntry
                {
                    Items = SortFileItems(rootItems),
                    HasMore = false,
                    // ★ LoadDirAsync 缓存命中一律走 restore:true → ApplyDirView 只铺
                    //   RevealCount 条。GitHub 预填的缓存从没被"看过"，RevealCount 默认 0
                    //   → RevealUpTo(0) 一条都不显示（用户报"提示有数据但列表空"）。
                    //   这里显式设成全部铺开。
                    RevealCount = rootItems.Count,
                };

                // ---- Releases 层（fid "ghr:releases"）= 各 release 目录行 ----
                var releaseItems = new List<ShareFileItem>();
                for (int i = 0; i < releases.Count; i++)
                    releaseItems.Add(GhMakeReleaseItem(releases[i], i));
                _dirCache[DirCacheKey("ghr:releases")] = new DirCacheEntry
                {
                    Items = SortFileItems(releaseItems),
                    HasMore = false,
                    RevealCount = releaseItems.Count,
                };

                // ---- 每个 release 的 assets 层预填缓存（API 响应自带 assets，零额外请求）----
                foreach (GitHubRelease r in releases)
                {
                    var aItems = GhMakeAssetRows(r);   // 含 zipball/tarball 源码包行
                    _dirCache[DirCacheKey(GhReleaseFid(r.TagName))] = new DirCacheEntry
                    {
                        Items = SortFileItems(aItems),
                        HasMore = false,
                        RevealCount = aItems.Count,   // ★ 同上：缓存命中 restore 要铺开全部
                    };
                }

                // ---- 根代码层（fid "ghs:"+branch）预填 tree（单层，不递归）----
                // 只预填这一层：子目录走 GhPrepareDirCache 懒加载，避免一次拉全树打爆 60/h。
                // 🚨 两段式：网络在 Task.Run，UI 对象构造（ApplyIcon/SortFileItems）留在 UI 线程。
                List<GitHubTreeEntry> rootEntries = null;
                try
                {
                    rootEntries = await Task.Run(() =>
                        GitHubApiClient.GetTreeAsync(_ghOwner, _ghRepo, branch));
                }
                catch (Exception ex)
                {
                    Log("[GitHub] 获取源码树失败：" + ex.Message);
                }
                GhPrepareSourceCache(branch, rootEntries, isRoot: true);

                // ---- README：后台只跑纯数据 API，await 回 UI 线程后再碰 WPF 控件 ----
                //（吸取上一单跨线程 bug 教训：TextBlock/Visibility 必须在 UI 线程设置）
                _ = LoadGitHubReadmeAsync(link.Owner, link.Repo, branch);

                // ---- 记解析历史（去重 key = 仓库主地址；providerId="github"）----
                // 【2026-12-03 用户反馈】历史记录会重复：同一仓库解析
                // `github.com/o/r` 和 `github.com/o/r/releases/tag/v1.5.4` 各记一条，
                // 列表里出现两条同名仓库。用户要求「只要仓库一致 那么只保留主地址，
                // release去掉」→ 所以这里**恒用仓库主地址**作为 pwdId/shareUrl，
                // 不管用户从哪个子路径进来的（tag 直达 / 源码 / release），都归并成一条。
                try
                {
                    string repoRootUrl = "https://github.com/" + link.Owner + "/" + link.Repo;
                    HistoryStore.AddShareHistory(repoRootUrl, "", "0",
                        link.Owner + "/" + link.Repo, true, "github", repoRootUrl);
                }
                catch { }

                if (!string.IsNullOrEmpty(preselectTag))
                {
                    // ---- releases/tag/{tag} 链接：直接落到该 tag 的附件层 ----
                    GitHubRelease hit = null;
                    foreach (GitHubRelease r in releases)
                        if (string.Equals(r.TagName, preselectTag, StringComparison.Ordinal))
                        { hit = r; break; }

                    if (hit == null)
                    {
                        // tag 不在第一页（草稿/预发布/超过 100 个）→ 按 tag 单拉一次兜底。
                        GitHubRelease byTag = await Task.Run(() =>
                            GitHubApiClient.GetReleaseByTagAsync(link.Owner, link.Repo, preselectTag));
                        if (byTag == null)
                        {
                            ShowDownloadHint("未找到 release " + preselectTag + "，请确认链接。");
                            Log("[GitHub] 未找到 release " + preselectTag + "（404 或网络失败）");
                            return;
                        }
                        releases.Insert(0, byTag);
                        _ghReleases = releases;
                        var one = GhMakeAssetRows(byTag);   // 含 zipball/tarball 源码包行
                        _dirCache[DirCacheKey(GhReleaseFid(byTag.TagName))] = new DirCacheEntry
                        {
                            Items = SortFileItems(one),
                            HasMore = false,
                            RevealCount = one.Count,  // ★ 同上：缓存命中 restore 要铺开全部
                        };
                        hit = byTag;
                    }

                    // 父链：根 "0"(代码/Releases) → "ghr:releases" → 该 tag 的 assets 层
                    // （2026-12-14 新增代码入口后，tag assets 的父级是 Releases 层）
                    _fidStack.Push("0");
                    _fidStack.Push("ghr:releases");
                    _curFid = GhReleaseFid(hit.TagName);
                    _pathList.Add("Releases");
                    _pathList.Add(string.IsNullOrEmpty(hit.TagName) ? "(无 tag)" : hit.TagName);
                    UpdatePathText();
                    await LoadDirAsync(_curFid);
                    // 【2026-12-13】解析完成不弹提示条：列表自身就是反馈（用户要清爽）。
                    // 失败提示（未找到 release / 网络失败）照旧保留。
                }
                else
                {
                    // ---- 普通 repo 链接：第一级 = releases 列表 ----
                    UpdatePathText();
                    await LoadDirAsync("0");
                    // 【2026-12-13】同上：不弹成功提示条。
                }
            }
            catch (Exception ex)
            {
                Log("[GitHub] 解析失败：" + ex.Message);
                ShowDownloadHint("GitHub 解析失败：" + ex.Message + "（可能是网络问题或 rate limit）");
            }
            finally
            {
                SetBusy(false);
                await EndBusyAsync(ParseBtn, t0);
            }
        }

        /// <summary>releases 层目录行：tag 作名、发布时间作第二行、大小列显示「—」。</summary>
        private ShareFileItem GhMakeReleaseItem(GitHubRelease r, int index)
        {
            string tag = string.IsNullOrEmpty(r.TagName) ? "(无 tag)" : r.TagName;
            var item = new ShareFileItem
            {
                Fid = GhReleaseFid(string.IsNullOrEmpty(r.TagName) ? "release-" + index : r.TagName),
                Name = r.Prerelease ? tag + "【预发布】" : tag,
                IsDir = true,
                UpdatedAt = GhIsoToUnix(r.PublishedAt),
            };
            // 文件夹大小列原本显示"计算中…"（等后台递归求和）；GitHub release 没有目录
            // 大小概念，标成"算失败"让它显示「—」，避免误导。
            item.DirSizeFailed = true;
            ShareFileItem.ApplyIcon(item);
            return item;
        }

        /// <summary>assets 层文件行：扩展名图标 + 名称 + 大小 + 直链（下载分流用）。</summary>
        private ShareFileItem GhMakeAssetItem(GitHubAsset a)
        {
            var item = new ShareFileItem
            {
                Fid = "gha:" + a.DownloadUrl,     // 直链全局唯一，天然不与夸克 fid 冲突
                Name = a.Name,
                Size = a.Size,                    // API 自带大小，入队即有准确进度
                IsDir = false,
                DirectUrl = a.DownloadUrl,        // 非空 = GitHub 附件：下载选中时直链分流
                UpdatedAt = GhIsoToUnix(a.UpdatedAt),
            };
            ShareFileItem.ApplyIcon(item);
            return item;
        }

        /// <summary>
        /// 生成一个 release 的完整文件行列表：最前面插入 GitHub 自动生成的
        /// 「Source code (zip)/(tar.gz)」（不在 assets 数组里，来自 release 的
        /// ZipballUrl/TarballUrl），后面才是普通 assets。
        /// 🚨 文件名必须带 .zip / .tar.gz 后缀：保证落盘后是有效压缩包，
        /// 同时 ApplyIcon 会按扩展名自动选 Zip 类型图标。
        /// </summary>
        private List<ShareFileItem> GhMakeAssetRows(GitHubRelease release)
        {
            var rows = new List<ShareFileItem>();
            if (release == null) return rows;

            // ---- GitHub 自动源码包（zipball / tarball）----
            // Core 提供 ReleaseSourceUrl：把 api.github.com 的 zipball 地址换成
            // **可直接下载**的 codeload URL（api 地址会 302 且需要 Token，不适合直下）。
            // 文件名带 owner-repo-tag + .zip/.tar.gz 后缀：保证落盘扩展名正确，
            // ApplyIcon 按扩展名自动选 Zip 类型图标；tag 里有路径字符时 Core 已处理。
            string tagForUrl = release.TagName ?? "";
            if (!string.IsNullOrEmpty(release.ZipballUrl))
            {
                string zipUrl = GitHubApiClient.ReleaseSourceUrl(
                    release.ZipballUrl, _ghOwner, _ghRepo, tagForUrl);
                if (!string.IsNullOrEmpty(zipUrl))
                {
                    var zip = new ShareFileItem
                    {
                        Fid = "gha:" + zipUrl,   // 直链全局唯一，复用 gha: 前缀
                        Name = _ghOwner + "-" + _ghRepo + "-" + tagForUrl + "-Source.zip",
                        Size = 0,                 // GitHub 不提供大小，交给下载器探测
                        IsDir = false,
                        DirectUrl = zipUrl,       // codeload 直链，走 MirrorUrl 镜像 + 多线程
                    };
                    ShareFileItem.ApplyIcon(zip); // 按 .zip 选 Zip 图标
                    rows.Add(zip);
                }
            }
            if (!string.IsNullOrEmpty(release.TarballUrl))
            {
                string tarUrl = GitHubApiClient.ReleaseSourceUrl(
                    release.TarballUrl, _ghOwner, _ghRepo, tagForUrl, tarball: true);
                if (!string.IsNullOrEmpty(tarUrl))
                {
                    var tar = new ShareFileItem
                    {
                        Fid = "gha:" + tarUrl,
                        Name = _ghOwner + "-" + _ghRepo + "-" + tagForUrl + "-Source.tar.gz",
                        Size = 0,
                        IsDir = false,
                        DirectUrl = tarUrl,
                    };
                    ShareFileItem.ApplyIcon(tar); // 按 .tar.gz 选 Zip 图标
                    rows.Add(tar);
                }
            }

            // ---- 普通 assets ----
            if (release.Assets != null)
                foreach (GitHubAsset a in release.Assets)
                {
                    if (a == null || string.IsNullOrEmpty(a.DownloadUrl)) continue;
                    rows.Add(GhMakeAssetItem(a));
                }
            return rows;
        }

        /// <summary>GitHub API 的 ISO 时间串 → Unix 秒（UpdatedAt setter 要 unix 秒）；失败返回 0。</summary>
        private static long GhIsoToUnix(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return 0;
            DateTime t;
            try { t = DateTime.Parse(iso, null, System.Globalization.DateTimeStyles.AdjustToUniversal); }
            catch { return 0; }
            try { return ((DateTimeOffset)t).ToUnixTimeSeconds(); }
            catch { return 0; }
        }

        /// <summary>
        /// 【UI 线程方法】源码树层（fid "ghs:"+sha）：把已拉到的 tree 条目映射成
        /// ShareFileItem 并填进 _dirCache（YunX 同款：目录用 sha 作 fid，文件用 path + raw 直链）。
        /// <para>🚨【2026-12-14 线程修】网络请求（GetTreeAsync）必须由调用方在 Task.Run 里
        /// 单独完成，本方法**只做 UI 对象构造**：ShareFileItem.ApplyIcon 内部会碰 WPF
        /// 图标/BitmapImage（DispatcherObject），SortFileItems 也可能读 UI 状态，
        /// 放到后台线程会抛「调用线程无法访问此对象，因为另一个线程拥有该对象」。</para>
        /// <para>只预填请求的那一层，子目录进入时由 GhPrepareDirCache 懒加载；
        /// 根层（sha==defaultBranch）额外插一行"下载完整源码 ZIP"。</para>
        /// </summary>
        private void GhPrepareSourceCache(string sha, List<GitHubTreeEntry> entries, bool isRoot = false)
        {
            if (string.IsNullOrEmpty(sha)) return;
            string key = DirCacheKey("ghs:" + sha);
            if (_dirCache.ContainsKey(key)) return;   // 已预填不重复请求

            var items = new List<ShareFileItem>();
            if (entries != null)
            {
                foreach (GitHubTreeEntry e in entries)
                {
                    if (e == null || string.IsNullOrEmpty(e.path)) continue;
                    // 树条目 path 是相对仓库根的完整路径（如 app/src/main/...），
                    // 显示名只取最后一段；fid 保留完整信息。
                    string name = e.path;
                    int slash = name.LastIndexOf('/');
                    if (slash >= 0) name = name.Substring(slash + 1);

                    if (string.Equals(e.type, "tree", StringComparison.Ordinal))
                    {
                        var dir = new ShareFileItem
                        {
                            Fid = "ghs:" + e.sha,    // 目录用 sha：同名目录可共存
                            Name = name,
                            IsDir = true,
                        };
                        dir.DirSizeFailed = true;
                        ShareFileItem.ApplyIcon(dir);
                        items.Add(dir);
                    }
                    else
                    {
                        var file = new ShareFileItem
                        {
                            Fid = "ghsfile:" + e.path,
                            Name = name,
                            Size = e.size,
                            IsDir = false,
                            // raw 直链（逐段 URL 编码已由 RawFileUrl 处理）
                            DirectUrl = GitHubUrlBuilder.RawFileUrl(_ghOwner, _ghRepo, _ghBranch, e.path),
                        };
                        ShareFileItem.ApplyIcon(file);
                        items.Add(file);
                    }
                }
            }

            // 根代码层首项：下载完整源码 ZIP（YunX ResolveViewModel.kt:1551-1564）
            if (isRoot || string.Equals(sha, _ghBranch, StringComparison.Ordinal))
            {
                var zip = new ShareFileItem
                {
                    Fid = "ghszip:" + sha,
                    Name = "下载完整源码 ZIP",
                    IsDir = false,
                    Size = 0,   // zip 大小 API 未给，交给下载器探测
                    DirectUrl = GitHubUrlBuilder.ZipUrl(_ghOwner, _ghRepo, _ghBranch),
                };
                ShareFileItem.ApplyIcon(zip);
                items.Add(zip);
            }

            _dirCache[key] = new DirCacheEntry
            {
                Items = SortFileItems(items),
                HasMore = false,
                // ★ 血泪坑：restore 命中只铺 RevealCount 条，不设就是空列表。
                RevealCount = items.Count,
            };
        }

        /// <summary>
        /// EnterFolder 的 GitHub 钩子：确保目标目录层的缓存已就位。
        /// 正常流程在 <see cref="GhOpenRepoAsync"/> 里已一次填好；这里只兜底
        /// （tag 兜底单拉/源码子目录懒加载/缓存被旁路清掉的情况），**不拦截**，
        /// 填完让原 EnterFolder 逻辑照走（缓存命中即零网络）。
        /// </summary>
        private void GhPrepareDirCache(ShareFileItem dir)
        {
            try
            {
                if (!_ghActive || dir == null || dir.Fid == null) return;

                // ---- 源码树子目录：按需拉单层 tree（ghs: 前缀）----
                // EnterFolder 在 UI 线程调用本钩子；GetTreeAsync 是同步实现（内部 .GetAwaiter().GetResult()），
                // 会短暂卡 UI（单层请求，网络在 API 层，通常很快）——比在后台线程构造
                // WPF 对象（必崩）安全得多。UI 对象构造仍在本方法（UI 线程）内完成。
                if (dir.Fid.StartsWith("ghs:", StringComparison.Ordinal))
                {
                    string sha = dir.Fid.Substring("ghs:".Length);
                    if (_dirCache.ContainsKey(DirCacheKey("ghs:" + sha))) return;
                    List<GitHubTreeEntry> entries = null;
                    try
                    {
                        entries = GitHubApiClient.GetTreeAsync(_ghOwner, _ghRepo, sha);
                    }
                    catch (Exception ex)
                    {
                        Log("[GitHub] 获取源码树失败：" + ex.Message);
                    }
                    GhPrepareSourceCache(sha, entries);   // UI 线程：构造 + 填缓存（设 RevealCount）
                    return;
                }
                // ghsfile:/ghszip: 是文件不是目录，不进这个钩子。

                // ---- release assets 层（ghr: 前缀）----
                if (!dir.Fid.StartsWith("ghr:", StringComparison.Ordinal)) return;
                string key = DirCacheKey(dir.Fid);
                if (_dirCache.ContainsKey(key)) return;

                // "ghr:releases" = 所有 release 的目录行（与根层构造同款）。
                if (string.Equals(dir.Fid, "ghr:releases", StringComparison.Ordinal))
                {
                    var rItems = new List<ShareFileItem>();
                    for (int i = 0; i < _ghReleases.Count; i++)
                        rItems.Add(GhMakeReleaseItem(_ghReleases[i], i));
                    _dirCache[key] = new DirCacheEntry
                    {
                        Items = SortFileItems(rItems), HasMore = false, RevealCount = rItems.Count,
                    };
                    return;
                }

                // 缓存缺失：按 fid 里的 tag 从已拉列表恢复，找不到就摆一个空层。
                string tag = dir.Fid.Substring("ghr:".Length);
                var items = new List<ShareFileItem>();
                foreach (GitHubRelease r in _ghReleases)
                {
                    if (!string.Equals(r.TagName, tag, StringComparison.Ordinal)) continue;
                    items.AddRange(GhMakeAssetRows(r));   // 含 zipball/tarball 源码包行
                    break;
                }
                _dirCache[key] = new DirCacheEntry { Items = SortFileItems(items), HasMore = false, RevealCount = items.Count };
            }
            catch { }
        }

        // ====================================================================
        //  README 展示（2026-12-14，YunX loadGitHubRoot 同款）
        // ====================================================================

        /// <summary>
        /// README 轻量格式化：把 Markdown 源码变成「人看着像文档」的纯文本。
        /// <para>【用户原话 2026-12-13】「下面都是未渲染的 md 格式，改成可以直接渲染成
        /// 可以看的图片和图标之类 还有标题」→ 后续「那算了，不过文字之类可以渲染
        /// 主要是源码 要能下载」：**放弃图片/图标渲染**，只要求文字可读。</para>
        /// <para>处理范围（够用即止，不做完美 Markdown）：</para>
        /// <list type="bullet">
        /// <item>标题 #/##/### → 去井号 + 前置「■ / ▪ / ·」层级标识</item>
        /// <item>粗体 **x** / __x__、斜体 *x*、行内代码 `x` → 去符号留字</item>
        /// <item>[文字](链接) → 只留文字（外链在后面用括号保留域名，便于辨认）</item>
        /// <item>![alt](img) 与所有 &lt;img&gt; 标签 → 整行/整段剥除</item>
        /// <item>HTML 标签（p/div/table/tr/td/b/sub/a/br…）→ 剥标签，&lt;br&gt; 变换行</item>
        /// <item>&gt; 引用 / &gt; [!TIP] → 去 &gt; 号，前置「💡 」或「│ 」</item>
        /// <item>--- 分隔线 → 「────────」</item>
        /// <item>列表 - / * / 1. → 保留符号（本来就可读），统一成「• 」</item>
        /// <item>HTML 实体 &amp;nbsp; &amp;amp; 等 → 还原</item>
        /// </list>
        /// </summary>
        private static string GhFormatReadmeForDisplay(string md)
        {
            if (string.IsNullOrEmpty(md)) return md;

            var sb = new System.Text.StringBuilder(md.Length);
            string[] lines = md.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            foreach (string rawLine in lines)
            {
                string line = rawLine;

                // ---- 图片：先整段剥除（Markdown 图片 + HTML img 标签）----
                // ![alt](url) —— 连同可能存在的包裹链接 [![alt](img)](link) 一起清掉
                line = System.Text.RegularExpressions.Regex.Replace(line, @"\[!\[[^\]]*\]\([^)]*\)\]\([^)]*\)", "");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"!\[[^\]]*\]\([^)]*\)", "");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"<img\b[^>]*>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                line = System.Text.RegularExpressions.Regex.Replace(line, @"<a\b[^>]*>\s*</a>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                // ---- <br> 变换行，其余 HTML 标签直接剥掉 ----
                line = System.Text.RegularExpressions.Regex.Replace(line, @"<br\s*/?>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                line = System.Text.RegularExpressions.Regex.Replace(line, @"</?(p|div|table|thead|tbody|tr|td|th|b|strong|i|em|sub|sup|a|span|details|summary|h[1-6])\b[^>]*>", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                // ---- 标题：去井号，加层级标识（用户要「还有标题」能看出来）----
                var h = System.Text.RegularExpressions.Regex.Match(line, @"^(#{1,6})\s+(.*)$");
                if (h.Success)
                {
                    int level = h.Groups[1].Value.Length;
                    string title = h.Groups[2].Value.Trim();
                    if (title.Length > 0)
                    {
                        string mark = level == 1 ? "■ " : (level == 2 ? "▪ " : "· ");
                        sb.Append(mark).Append(title).Append('\n');
                        // 一级标题下补一条分隔线，视觉上分出章节
                        if (level == 1) sb.Append("────────────────────────").Append('\n');
                        continue;
                    }
                }

                // ---- 分隔线 ----
                if (System.Text.RegularExpressions.Regex.IsMatch(line.Trim(), @"^([-*_])\1{2,}$"))
                {
                    sb.Append("────────────────────────").Append('\n');
                    continue;
                }

                // ---- 引用块（含 GitHub 的 > [!TIP] 告警语法）----
                var q = System.Text.RegularExpressions.Regex.Match(line, @"^\s*>\s?(.*)$");
                if (q.Success)
                {
                    string inner = q.Groups[1].Value.Trim();
                    string prefix = "│ ";
                    var alert = System.Text.RegularExpressions.Regex.Match(inner, @"^\[!(TIP|NOTE|IMPORTANT|WARNING|CAUTION)\]\s*(.*)$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (alert.Success)
                    {
                        prefix = "💡 ";
                        inner = alert.Groups[2].Value.Trim();
                    }
                    if (inner.Length > 0) sb.Append(prefix).Append(inner).Append('\n');
                    continue;
                }

                // ---- 列表：- / * / + / 1. → 「• 」----
                var li = System.Text.RegularExpressions.Regex.Match(line, @"^\s{0,3}[-*+]\s+(.*)$");
                if (li.Success)
                {
                    sb.Append("  • ").Append(li.Groups[1].Value.Trim()).Append('\n');
                    continue;
                }
                var oli = System.Text.RegularExpressions.Regex.Match(line, @"^\s{0,3}(\d+)\.\s+(.*)$");
                if (oli.Success)
                {
                    sb.Append("  ").Append(oli.Groups[1].Value).Append(". ").Append(oli.Groups[2].Value.Trim()).Append('\n');
                    continue;
                }

                // ---- 行内标记：粗体/斜体/行内代码 → 去符号 ----
                line = System.Text.RegularExpressions.Regex.Replace(line, @"\*\*([^*]+)\*\*", "$1");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"__([^_]+)__", "$1");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"(?<!\*)\*([^*\s][^*]*)\*(?!\*)", "$1");
                line = System.Text.RegularExpressions.Regex.Replace(line, @"`([^`]*)`", "$1");

                // ---- 链接 [文字](url) → 文字（url 短就在括号里留着，长则省略）----
                line = System.Text.RegularExpressions.Regex.Replace(line, @"\[([^\]]+)\]\(([^)\s]+)[^)]*\)",
                    m =>
                    {
                        string label = m.Groups[1].Value;
                        string url = m.Groups[2].Value;
                        // 站内相对链接（README.md、docs/xx.md 之类）直接省略，噪音太大
                        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return label;
                        try
                        {
                            string host = new Uri(url).Host;
                            return label + "（" + host + "）";
                        }
                        catch { return label; }
                    });

                // ---- HTML 实体还原 ----
                line = line.Replace("&nbsp;", " ")
                           .Replace("&lt;", "<").Replace("&gt;", ">")
                           .Replace("&quot;", "\"").Replace("&#39;", "'")
                           .Replace("&amp;", "&");

                sb.Append(line.TrimEnd()).Append('\n');
            }

            // 收尾：压缩 3 个以上连续空行为 1 个空行，去掉首尾空行
            string result = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n");
            return result.Trim();
        }

        /// <summary>README 正文默认高度（像素）。</summary>
        private const double GhReadmeDefaultHeight = 180;

        /// <summary>README 高度上限：别让它把文件列表挤没了。</summary>
        private const double GhReadmeMaxHeight = 900;

        /// <summary>
        /// 拖拽条拖完：把 README 正文高度写回设置（用户要求「可以上下调整高度…并且记忆」）。
        /// </summary>
        private void OnGhReadmeSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            try
            {
                if (GhReadmeBrowser == null || _settings == null) return;
                double h = GhReadmeBrowser.ActualHeight;
                if (h <= 0) return;
                if (h < 60) h = 60;                       // 太小了没法读
                if (h > GhReadmeMaxHeight) h = GhReadmeMaxHeight;
                _settings.GhReadmeHeight = h;
                SettingsStore.Save(_settings);
            }
            catch { }
        }

        /// <summary>
        /// 把记住的 README 高度应用到正文区（解析仓库、展开时调用）。
        /// </summary>
        private void ApplyGhReadmeHeight()
        {
            try
            {
                if (GhReadmeBrowser == null) return;
                double h = (_settings != null && _settings.GhReadmeHeight > 0)
                    ? _settings.GhReadmeHeight : GhReadmeDefaultHeight;
                if (h < 60) h = GhReadmeDefaultHeight;
                if (h > GhReadmeMaxHeight) h = GhReadmeMaxHeight;
                GhReadmeBrowser.Height = h;
            }
            catch { }
        }

        /// <summary>
        /// 异步拉仓库 README 并展示在文件列表下方。
        /// 🚨 GetReadmeAsync 是纯数据 API，放 Task.Run；await 之后回到 UI 线程
        /// 才能碰 WPF 控件（Visibility / TextBox.Text / TextBlock.Text）。
        /// 无 README 或失败 → 整块静默隐藏，不打断用户。
        /// </summary>
        private async Task LoadGitHubReadmeAsync(string owner, string repo, string branch)
        {
            string md = null;
            try
            {
                md = await Task.Run(() => GitHubApiClient.GetReadmeAsync(owner, repo, branch))
                    .ConfigureAwait(true);   // true = 回到 UI 线程
            }
            catch (Exception ex)
            {
                Log("[GitHub] 获取 README 失败：" + ex.Message);
            }

            // 以下全在 UI 线程执行
            try
            {
                if (GhReadmePanel == null) return;
                if (string.IsNullOrEmpty(md))
                {
                    GhReadmePanel.Visibility = System.Windows.Visibility.Collapsed;
                    return;
                }
                // 【2026-12-14】GitHub 风格渲染：MarkdownRenderer.ToHtml 生成完整 HTML
                //（深色 CSS / 标题 / 代码块 / 表格 / 粗体 / 链接 + 图片镜像），
                // WebBrowser.NavigateToString 加载。全程在 UI 线程（ConfigureAwait(true) 已保证）。
                // 旧的纯文本格式化 GhFormatReadmeForDisplay 不再用于展示。
                string html = MarkdownRenderer.ToHtml(md, owner, repo, branch,
                    _settings != null ? _settings.GitHubMirrorPrefix : null);
                GhReadmeTitle.Text = "README.md · " + owner + "/" + repo;
                GhReadmeBrowser.NavigateToString(html);
                // 应用上次拖拽记住的高度（用户要求「并且记忆」）
                ApplyGhReadmeHeight();
                GhReadmePanel.Visibility = System.Windows.Visibility.Visible;
                // 默认展开（用户上次手动收起过也重置，换仓库就是新上下文）
                GhReadmeBrowser.Visibility = System.Windows.Visibility.Visible;
                if (GhReadmeSplitter != null)
                    GhReadmeSplitter.Visibility = System.Windows.Visibility.Visible;
                GhReadmeToggleText.Text = "收起";
            }
            catch (Exception ex)
            {
                try { Log("[GitHub] 展示 README 失败：" + ex.Message); } catch { }
            }
        }

        /// <summary>README 区折叠按钮：收起/展开正文（默认展开）。</summary>
        private void OnGhReadmeToggle(object sender, System.Windows.RoutedEventArgs e)
        {
            try
            {
                if (GhReadmeBrowser == null) return;
                bool nowVisible = GhReadmeBrowser.Visibility == System.Windows.Visibility.Visible;
                GhReadmeBrowser.Visibility = nowVisible
                    ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
                // 收起时把拖拽条也藏起来（否则留一条 6px 的空隙和可拖区域）
                if (GhReadmeSplitter != null)
                    GhReadmeSplitter.Visibility = nowVisible
                        ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
                GhReadmeToggleText.Text = nowVisible ? "展开" : "收起";
            }
            catch { }
        }

        /// <summary>
        /// README WebBrowser 导航拦截（安全红线，契约 §1）：
        /// README 里的外链**不许在面板内导航**（防脚本文档/跟踪链接），一律取消并
        /// 走系统浏览器（徽章点击仍能跳 GitHub）。首次 NavigateToString 触发的
        /// about:blank 放行，否则 HTML 根本加载不出来。
        /// </summary>
        private void OnGhReadmeNavigating(object sender,
            System.Windows.Navigation.NavigatingCancelEventArgs e)
        {
            try
            {
                if (e == null || e.Uri == null) return;   // NavigateToString 的 about:blank 无 Uri
                string abs = e.Uri.AbsoluteUri ?? "";
                if (abs.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return;
                if (!e.Uri.IsAbsoluteUri || !(
                    e.Uri.Scheme == Uri.UriSchemeHttp || e.Uri.Scheme == Uri.UriSchemeHttps))
                {
                    e.Cancel = true;   // javascript:/file:/data: 等一律拒绝
                    return;
                }
                e.Cancel = true;       // 外链也拒绝在 WB 内导航
                Process.Start(new ProcessStartInfo(abs) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                try { Log("[README] 打开外链失败：" + ex.Message); } catch { }
                e.Cancel = true;
            }
        }

        /// <summary>离开 GitHub 列表模式（用户重新解析了夸克/UC 分享时调用）。</summary>
        private void GhLeaveMode()
        {
            _ghActive = false;
            _ghOwner = null;
            _ghRepo = null;
            // 隐藏 README 区（GitHub 上下文已结束）+ 释放 WebBrowser 页面
            try
            {
                if (GhReadmePanel != null)
                    GhReadmePanel.Visibility = System.Windows.Visibility.Collapsed;
                if (GhReadmeBrowser != null)
                    GhReadmeBrowser.NavigateToString("");
            }
            catch { }
        }

        // ====================================================================
        //  下载分流：GitHub asset 直链不走夸克取链
        // ====================================================================

        /// <summary>
        /// 「下载选中」等入口的 GitHub 分流：选中的条目里含 GitHub 附件
        ///（DirectUrl 非空）时返回 true 并直接入队 —— 不走 CollectFilesAsync /
        /// GetDownloadItemsAsync / FetchUrlsWithRetryAsync（那些是 fid/取链语义）。
        /// 多线程下载照旧（StartDownloadFromItems 同一管线）。
        /// </summary>
        private bool GhTryDownloadDirect(List<ShareFileItem> selected)
        {
            if (selected == null || selected.Count == 0) return false;

            bool anyGh = false;
            foreach (ShareFileItem f in selected)
                if (f != null && f.DirectUrl != null) { anyGh = true; break; }
            if (!anyGh) return false;

            var items = new List<DownloadItem>();
            foreach (ShareFileItem f in selected)
            {
                if (f == null || string.IsNullOrEmpty(f.DirectUrl)) continue;
                Log("[GitHub] 附件入队：" + f.Name + "（" + FormatSize(f.Size) + "）");
                items.Add(new DownloadItem
                {
                    Name = f.Name,
                    Url = GitHubUrlBuilder.MirrorUrl(f.DirectUrl, _settings.GitHubMirrorPrefix),
                    Size = f.Size,
                    RelDir = GhRelDir(),     // 按仓库名分文件夹：OutDir\owner\repo\
                    FromShare = false,
                    ProviderId = "",        // 无网盘 provider：换链路径按 Fid 空值短路
                });
            }
            if (items.Count == 0)
            {
                ShowDownloadHint("选中的条目里没有可下载的 GitHub 附件。");
                return true;
            }
            StartDownloadFromItems(items);
            ShowDownloadHint("已加入 " + items.Count + " 个 GitHub 附件下载");
            return true;
        }

        /// <summary>
        /// GetDownloadItemsAsync 的 GitHub 分流：把带 DirectUrl 的条目直接构造成
        /// DownloadItem（镜像前缀 + 多线程下载照旧），跳过夸克批量取链与直链缓存。
        /// </summary>
        private List<DownloadItem> GhBuildDownloadItems(List<ShareFileItem> files)
        {
            var items = new List<DownloadItem>();
            foreach (ShareFileItem f in files)
            {
                if (f == null || string.IsNullOrEmpty(f.DirectUrl)) continue;
                Log("[GitHub] 直链：" + f.Name);
                items.Add(new DownloadItem
                {
                    Name = f.Name,
                    Url = GitHubUrlBuilder.MirrorUrl(f.DirectUrl, _settings.GitHubMirrorPrefix),
                    Size = f.Size,
                    RelDir = GhRelDir(),     // 同上：g 获取直链也按仓库名分文件夹
                    FromShare = false,
                    ProviderId = "",
                });
            }
            return items;
        }

        /// <summary>这批条目里是否混有 GitHub 附件（任一 DirectUrl 非空即算）。</summary>
        private static bool GhHasDirectItems(List<ShareFileItem> files)
        {
            if (files == null) return false;
            foreach (ShareFileItem f in files)
                if (f != null && f.DirectUrl != null) return true;
            return false;
        }

        // ---------- 剪贴板自动解析 GitHub 链接（2026-12-13 新增） ----------

        // 剪贴板连发去重：一次复制可能触发多条剪贴板通知，同一条 GitHub 链接
        // 在窗口期内只解析一次。与网盘侧 _clipboardLastPwdId/_clipboardLastAtMs 同模式，
        // 但字段放本 partial 文件（避免动 MainWindow.xaml.cs 字段区）。
        private string _clipboardLastGitHubUrl;
        private long _clipboardLastGitHubAtMs;

        /// <summary>
        /// 剪贴板自动解析 GitHub 链接（在 OnClipboardChanged 里 FindShareUrl 返回 null 的分支调用）。
        /// <para>【识别必须严格】剪贴板是后台行为，只认 http(s)://github.com/ 或
        /// http(s)://www.github.com/ 开头的链接；raw.githubusercontent.com 等其他 GitHub 域
        /// 一律不进自动解析（用户复制普通 raw 文本不该触发下载）。</para>
        /// <para>GitHub 铺列表不写回剪贴板，不会形成自写剪贴板循环。</para>
        /// </summary>
        internal void TryAutoParseGitHubFromClipboard(string text)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text)) return;

                // 快速预筛：不含 github.com 直接返回，零成本放过绝大多数剪贴板内容。
                if (text.IndexOf("github.com", StringComparison.OrdinalIgnoreCase) < 0) return;

                // 严格域校验：第一个 URL 必须是 http(s)://(www.)github.com/ 开头。
                // （GitHubLinkParser 内部用 Match 不锚定域，理论上可能被
                // "https://evil.com?x=github.com/a/b" 这种串骗到 —— 剪贴板链路必须挡住。）
                Match m = Regex.Match(text, @"https?://(?:www\.)?github\.com/[A-Za-z0-9_.\-]", RegexOptions.IgnoreCase);
                if (!m.Success) return;

                GitHubLink link = GitHubLinkParser.Parse(text);
                if (link == null || link.Type == GitHubLinkType.None || link.Type == GitHubLinkType.Account)
                    return;

                // 连发去重：同一条链接在窗口期内只自动解析一次（模式同网盘侧）。
                string url = link.Url ?? text;
                long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                if (string.Equals(url, _clipboardLastGitHubUrl, StringComparison.Ordinal)
                    && nowMs - _clipboardLastGitHubAtMs < ClipboardDedupWindowMs)
                    return;
                _clipboardLastGitHubUrl = url;
                _clipboardLastGitHubAtMs = nowMs;

                Log("[GitHub] 剪贴板发现 GitHub 链接，自动解析：" + url);
                // 复用解析按钮同款流程：file 直链入队 / repo 铺列表选择下载。
                HandleGitHubParse(url);
            }
            catch (Exception ex)
            {
                try { Log("[GitHub] 剪贴板自动解析失败：" + ex.Message); } catch { }
            }
        }

        // ====================================================================
        //  平台图标（YunX PlatformLogos.kt 式一处映射，历史面板等共用）
        // ====================================================================

        /// <summary>
        /// 平台 id → 图标位图（资源缺失返回 null，调用方回落通用图标）。
        /// png 统一放 Resources\PlatformIcons\{id}.png（对齐现有命名规范）。
        /// </summary>
        internal static ImageSource GhPlatformIconOf(string providerId)
        {
            if (string.IsNullOrEmpty(providerId)) return null;
            try
            {
                var uri = new Uri("pack://application:,,,/Resources/PlatformIcons/"
                    + providerId.ToLowerInvariant() + ".png", UriKind.Absolute);
                var img = new BitmapImage();
                img.BeginInit();
                img.UriSource = uri;
                img.DecodePixelWidth = 20;
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch { return null; }
        }

        /// <summary>从 URL 取文件名（最后一段，去掉 query/fragment），作 Name 兜底。</summary>
        private static string FileNameFromUrl(string url)
        {
            string s = url;
            int q = s.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) s = s.Substring(0, q);
            int i = s.LastIndexOf('/');
            return i >= 0 ? s.Substring(i + 1) : s;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "?";
            const double KB = 1024, MB = KB * 1024, GB = MB * 1024;
            if (bytes >= GB) return (bytes / GB).ToString("F2") + " GB";
            if (bytes >= MB) return (bytes / MB).ToString("F1") + " MB";
            return (bytes / KB).ToString("F0") + " KB";
        }
    }

    /// <summary>
    /// 解析入口的静态桥接类：OnParseClick 里写
    /// <c>if (GitHubBridge.TryHandleParse(this, LinkBox.Text)) return;</c>
    /// （比任务书原定签名多传一个窗口实例 —— 拦截逻辑要调 Log/ShowDownloadHint/
    /// StartDownloadFromItems 等实例成员，静态类拿不到，故显式传入）。
    /// </summary>
    internal static class GitHubBridge
    {
        internal static bool TryHandleParse(MainWindow win, string text)
        {
            return win != null && win.HandleGitHubParse(text);
        }
    }
}
