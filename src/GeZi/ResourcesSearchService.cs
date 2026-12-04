// GeZi —— 资源搜索服务层：把文析（pan.dr7786.top）SSE hit 转成界面 ResourceItem
// 契约见 test/REAL_SEARCH_CONTRACT.md；本文件只做 DTO -> ResourceItem 的转换、去重与平台映射。
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Search;

namespace GeZi
{
    /// <summary>
    /// 资源搜索服务：调用 A-数据层的 WenxiSearchClient，把 SSE 批次里的 WenxiHit
    /// 转成界面可直接绑定的 ResourceItem，按链接去重后交给 UI 层（D）展示。
    /// </summary>
    public sealed class ResourcesSearchService
    {
        // 当前已转换的去重结果（供 UI 在 SSE 流式到达时增量展示，即使流未结束也能看到结果）。
        private volatile List<ResourceItem> _snapshot = new List<ResourceItem>();

        /// <summary>当前累积结果快照（copy）。onBatchCount 回调时 UI 可读它增量填充列表。</summary>
        public List<ResourceItem> CurrentSnapshot()
        {
            var snap = _snapshot;
            return snap == null ? new List<ResourceItem>() : new List<ResourceItem>(snap);
        }

        /// <summary>兼容旧调用：等价于 SearchAllAsync(keyword, ct, onBatchCount, 100)。</summary>
        public Task<List<ResourceItem>> SearchAllAsync(
            string keyword, CancellationToken ct, Action<int> onBatchCount)
        {
            return SearchAllAsync(keyword, ct, onBatchCount, 100);
        }

        /// <summary>
        /// 首次/加载更多统一入口：pageLimit 是本轮向服务端请求的 limit（100/200/300…）。
        /// A 的 Search 是同步方法，这里用 Task.Run 包成异步；
        /// onBatchCount 在每批 SSE 到达后回调当前累积条数（UI 切回 Dispatcher 由 UI 层负责）。
        /// </summary>
        public async Task<List<ResourceItem>> SearchAllAsync(
            string keyword, CancellationToken ct, Action<int> onBatchCount, int pageLimit)
        {
            var all = new List<ResourceItem>();
            // 按 ShareUrl 去重，忽略大小写；value 是 all 中的下标，便于「同链接保留标题更长的那条」。
            var indexByUrl = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var gate = new object();
            int processed = 0;      // 已处理到的 hit 下标（onBatch 传的是累积列表引用）
            int lastReported = -1;  // 避免进度值重复回调
            var client = new WenxiSearchClient();

            Action<IList<WenxiHit>> append = delegate(IList<WenxiHit> batch)
            {
                if (batch == null) return;

                int count;
                bool shouldReport;
                // SSE 是同步逐行读取，回调通常同线程；这里仍加锁以免疫任何线程切换。
                lock (gate)
                {
                    // A 的 onBatch 每次传「当前已累积的全部命中」引用，只处理上次之后新增的部分。
                    int total = batch.Count;
                    for (int i = processed; i < total; i++)
                    {
                        var hit = batch[i];
                        if (hit == null) continue;

                        var item = ConvertHit(hit);
                        string key = item.ShareUrl ?? string.Empty;
                        int existing;
                        if (!indexByUrl.TryGetValue(key, out existing))
                        {
                            indexByUrl[key] = all.Count;
                            all.Add(item);
                        }
                        else
                        {
                            var old = all[existing];
                            if ((item.Title ?? string.Empty).Length >
                                (old.Title ?? string.Empty).Length)
                            {
                                all[existing] = item;
                            }
                        }
                    }
                    processed = total;
                    count = all.Count;
                    shouldReport = count != lastReported;
                    if (shouldReport)
                    {
                        lastReported = count;
                        // 发布快照（copy），供 UI 在 SSE 未结束时也能增量展示已找到的结果。
                        _snapshot = new List<ResourceItem>(all);
                    }
                }

                if (onBatchCount != null && shouldReport) onBatchCount(count);
            };

            List<WenxiHit> final = null;
            await Task.Run(delegate
            {
                final = client.Search(keyword, pageLimit, ct, append);
            }, ct).ConfigureAwait(false);

            // 兜底：正常实现下每批都会回调（processed == final.Count），这里只防尾部遗漏。
            if (final != null) append(final);

            return all;
        }

        /// <summary>
        /// 本地按平台 id 过滤。all 或空 platformId 返回全部（copy 一份）；
        /// 匹配不到任何条目（含未知平台 id）返回空列表。
        /// </summary>
        public static List<ResourceItem> FilterByPlatform(IList<ResourceItem> all, string platformId)
        {
            var result = new List<ResourceItem>();
            if (all == null) return result;

            if (string.IsNullOrEmpty(platformId)
                || string.Equals(platformId, "all", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in all) result.Add(item);
                return result;
            }

            foreach (var item in all)
            {
                if (item == null) continue;
                if (string.Equals(item.PlatformId, platformId, StringComparison.OrdinalIgnoreCase))
                    result.Add(item);
            }
            return result;
        }

        /// <summary>
        /// 每平台最多保留 cap 条：按 PlatformId 分组，先到先留，保持原相对顺序；返回新列表。
        /// cap &lt;= 0 或 items 为 null 时返回空列表。
        /// </summary>
        public static List<ResourceItem> CapPerPlatform(IList<ResourceItem> items, int cap)
        {
            var result = new List<ResourceItem>();
            if (items == null || cap <= 0) return result;

            // 平台 id 大小写不敏感（与 FilterByPlatform 一致）。
            var countByPlatform = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item == null) continue;
                string platform = item.PlatformId ?? string.Empty;
                int seen;
                if (!countByPlatform.TryGetValue(platform, out seen)) seen = 0;
                if (seen >= cap) continue;
                countByPlatform[platform] = seen + 1;
                result.Add(item);
            }
            return result;
        }

        /// <summary>
        /// 把「新一页结果」合并进「已加载结果」：page 中 ShareUrl 不在 loaded 里的追加到尾部，
        /// 按 ShareUrl 去重（OrdinalIgnoreCase）；返回合并后的新列表，不修改入参。
        /// </summary>
        public static List<ResourceItem> MergePages(IList<ResourceItem> loaded, IList<ResourceItem> page)
        {
            var result = new List<ResourceItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (loaded != null)
            {
                foreach (var item in loaded)
                {
                    if (item == null) continue;
                    string key = item.ShareUrl ?? string.Empty;
                    if (!seen.Add(key)) continue;
                    result.Add(item);
                }
            }
            if (page != null)
            {
                foreach (var item in page)
                {
                    if (item == null) continue;
                    string key = item.ShareUrl ?? string.Empty;
                    if (!seen.Add(key)) continue;
                    result.Add(item);
                }
            }
            return result;
        }

        /// <summary>
        /// drive_type -> ResourceItem.PlatformId。null/空 -> quark；
        /// 未列出的值（google / 其他未知等）原样小写返回。
        /// </summary>
        public static string MapDriveType(string driveType)
        {
            if (string.IsNullOrEmpty(driveType)) return "quark";

            string s = driveType.Trim().ToLowerInvariant();
            switch (s)
            {
                case "quark":
                case "uc":
                case "xunlei":
                case "baidu":
                case "tianyi":
                case "115":
                case "pikpak":
                case "guangya":
                    return s;
                case "ali":
                case "aliyun":
                    return "ali";
                case "123":
                case "123pan":
                    return "123";
                default:
                    // google / 其他未知：原样小写
                    return s;
            }
        }

        /// <summary>单条 hit -> ResourceItem（字段规则严格照契约）。</summary>
        private static ResourceItem ConvertHit(WenxiHit hit)
        {
            string url = hit.Url ?? string.Empty;
            string title = string.IsNullOrEmpty(hit.Title) ? url : hit.Title;
            string passcode = string.IsNullOrEmpty(hit.Password)
                ? ParsePwdFromUrl(url)
                : hit.Password;

            return new ResourceItem
            {
                Title = title,
                Desc = hit.Description,
                ShareUrl = url,
                Passcode = passcode,
                PlatformId = MapDriveType(hit.DriveType),
                Health = LinkHealth.Unknown,
                Size = 0,
                SharedAt = default(DateTime),
                Format = string.Empty,
            };
        }

        /// <summary>从分享链接里解析 ?pwd=xxxx / &amp;pwd=xxxx，找不到返回空串。</summary>
        private static string ParsePwdFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;

            int pos = url.IndexOf("pwd=", StringComparison.OrdinalIgnoreCase);
            if (pos < 0) return string.Empty;

            int start = pos + 4;
            int end = url.Length;
            for (int i = start; i < url.Length; i++)
            {
                char c = url[i];
                if (c == '&' || c == '#' || c == '?' || c == '/' || c == ' ' || c == '"')
                {
                    end = i;
                    break;
                }
            }
            if (end <= start) return string.Empty;

            string raw = url.Substring(start, end - start);
            try
            {
                return Uri.UnescapeDataString(raw);
            }
            catch (UriFormatException)
            {
                return raw;
            }
        }
    }
}
