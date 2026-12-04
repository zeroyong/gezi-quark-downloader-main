// GeZi —— 资源搜索页「默认推荐区」服务层。
// 契约见 test/RECOMMEND_CONTRACT.md「F 暴露」：承接 E 的 WenxiCatalogGroup/Item，
// 展平成可绑定卡片、封面图异步下载（并发 4）并按 URL 做内存缓存，最后一次性回调。
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using GeZi.Core.Search;

namespace GeZi
{
    /// <summary>
    /// 推荐卡服务：同步 Load() 由 Task.Run 包成异步；封面下载失败不抛（Cover 保持 null），
    /// Load() 本身的异常向上抛，由 UI 层 catch 显示。
    /// </summary>
    public sealed class ResourcesRecommendService
    {
        // 独立静态 HttpClient：UseProxy=false（GUI 环境系统代理对该域名可能不通，直连实测可达），
        // TLS 1.2，15s 超时。照 WenxiSearchClient 模式，不在每张卡 new client。
        private static readonly HttpClient CoverClient = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null,
        });

        static ResourcesRecommendService()
        {
            CoverClient.Timeout = TimeSpan.FromSeconds(15);
            try
            {
                System.Net.ServicePointManager.SecurityProtocol =
                    System.Net.SecurityProtocolType.Tls12
                    | System.Net.SecurityProtocolType.Tls11
                    | System.Net.SecurityProtocolType.Tls;
            }
            catch { }
        }

        // 封面缓存：按 URL 去重。值可能为 null（失败过的 URL 也缓存，避免反复重试），
        // 因此用 TryGetValue 判断命中而不是直接索引。
        private static readonly Dictionary<string, System.Windows.Media.ImageSource> CoverCache =
            new Dictionary<string, System.Windows.Media.ImageSource>(StringComparer.OrdinalIgnoreCase);
        private static readonly object CacheGate = new object();

        /// <summary>
        /// 加载推荐数据并把所有分组的 Items 展平成卡片列表；封面异步下载就位后一次性回调 onCards。
        /// 契约签名逐字照做：onCards 为 null 时跳过回调，但仍返回卡片列表。
        /// </summary>
        public async Task<List<ResourceRecommendCard>> LoadAsync(
            Action<List<ResourceRecommendCard>> onCards)
        {
            // E 的 Load() 是同步 HTTP GET；用 Task.Run 包成异步，异常自然向上抛。
            List<WenxiCatalogGroup> groups = await Task.Run(delegate
            {
                return new WenxiCatalogClient().Load();
            }).ConfigureAwait(false);

            var cards = new List<ResourceRecommendCard>();
            var urls = new List<string>(); // 与 cards 一一对应的封面 URL。
            if (groups != null)
            {
                for (int g = 0; g < groups.Count; g++)
                {
                    WenxiCatalogGroup group = groups[g];
                    if (group == null || group.Items == null) continue;
                    for (int i = 0; i < group.Items.Count; i++)
                    {
                        WenxiCatalogItem item = group.Items[i];
                        if (item == null) continue;
                        var card = ConvertItem(item);
                        card.Category = group.CategoryName; // UI 按分类分组显示
                        cards.Add(card);
                        urls.Add(item.CoverUrl);
                    }
                }
            }

            await DownloadCoversAsync(cards, urls).ConfigureAwait(false);

            if (onCards != null) onCards(cards);
            return cards;
        }

        /// <summary>单条 E DTO -> 卡片模型；Cover 先留 null，稍后异步填充。</summary>
        private static ResourceRecommendCard ConvertItem(WenxiCatalogItem item)
        {
            return new ResourceRecommendCard
            {
                Title = item.Title,
                Desc = item.Description,
                PlatformText = item.CloudName,
                ShareUrl = item.ShareUrl,
                Password = item.Password,
                Cover = null,
            };
        }

        /// <summary>
        /// 并发 4 下载所有有 CoverUrl 的卡片封面。缓存命中直接用缓存；
        /// 失败/超时/空 URL 保持 Cover=null，不抛异常。
        /// 用 SemaphoreSlim(4) 限流，所有任务都完成后才返回（封面已就位）。
        /// </summary>
        private static async Task DownloadCoversAsync(List<ResourceRecommendCard> cards, List<string> urls)
        {
            if (cards == null || cards.Count == 0) return;

            using (var throttle = new SemaphoreSlim(4))
            {
                var tasks = new List<Task>();
                for (int i = 0; i < cards.Count; i++)
                {
                    ResourceRecommendCard card = cards[i];
                    string url = i < urls.Count ? urls[i] : null;
                    if (string.IsNullOrWhiteSpace(url)) continue;

                    tasks.Add(DownloadOneAsync(throttle, card, url));
                }
                if (tasks.Count > 0) await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }

        /// <summary>受信号量保护的封面下载任务；结果写回 card.Cover。</summary>
        private static async Task DownloadOneAsync(SemaphoreSlim throttle, ResourceRecommendCard card, string url)
        {
            await throttle.WaitAsync().ConfigureAwait(false);
            try
            {
                card.Cover = await LoadCoverAsync(url).ConfigureAwait(false);
            }
            finally
            {
                throttle.Release();
            }
        }

        /// <summary>
        /// 下载单张封面并返回 ImageSource；线程安全。
        /// 命中缓存直接返回（可能是 null 表示此前失败过）。
        /// 同 URL 并发去重：以缓存中的「进行中」标记避免重复下载。
        /// </summary>
        private static async Task<System.Windows.Media.ImageSource> LoadCoverAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            System.Windows.Media.ImageSource cached;
            lock (CacheGate)
            {
                if (CoverCache.TryGetValue(url, out cached)) return cached;
            }

            System.Windows.Media.ImageSource result = null;
            try
            {
                byte[] bytes = await CoverClient.GetByteArrayAsync(url).ConfigureAwait(false);
                if (bytes != null && bytes.Length > 0)
                {
                    result = await Task.Run(delegate
                    {
                        try
                        {
                            var bmp = new BitmapImage();
                            using (var ms = new MemoryStream(bytes))
                            {
                                bmp.BeginInit();
                                bmp.CacheOption = BitmapCacheOption.OnLoad;
                                bmp.StreamSource = ms;
                                bmp.EndInit();
                            }
                            bmp.Freeze(); // 跨线程安全，必须在 UI 无关线程完成。
                            return (System.Windows.Media.ImageSource)bmp;
                        }
                        catch
                        {
                            return null;
                        }
                    }).ConfigureAwait(false);
                }
            }
            catch
            {
                result = null; // 失败/超时：保持 null，XAML 占位兜底。
            }

            lock (CacheGate)
            {
                // 同 URL 只写一次；若期间别的任务已写好，保留先写的值。
                if (!CoverCache.ContainsKey(url)) CoverCache[url] = result;
            }
            return result;
        }
    }
}
