using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Script.Serialization;

namespace GeZi.Core.Search
{
    /// <summary>
    /// 文析分类推荐接口客户端：GET https://pan.dr7786.top/api/v1/resources/catalog
    /// 返回按分类分组的推荐资源。HTTP 基础设施照抄 WenxiSearchClient（静态 HttpClient、
    /// UseProxy=false、TLS 1.2、25s 超时、JavaScriptSerializer），但整包 JSON 非 SSE。
    /// 契约见 test/RECOMMEND_CONTRACT.md「接口契约 E」。缓存/并发/图片加载均不在本层。
    /// </summary>
    public sealed class WenxiCatalogClient
    {
        private const string CatalogUrl = "https://pan.dr7786.top/api/v1/resources/catalog";

        // 复用静态 HttpClient，避免每次加载 new 导致 TIME_WAIT socket 耗尽。
        // UseProxy=false：GUI 环境下系统代理对该域名可能不通导致挂起，直连实测可达。
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null,
        });

        static WenxiCatalogClient()
        {
            Client.Timeout = TimeSpan.FromSeconds(25);
            // 与 WenxiSearchClient 一致：显式启用 TLS 1.2（保留低版本兼容），
            // 避免 net48 协商到 TLS 1.0/SSLv3 报「未能创建 SSL/TLS 安全通道」。
            try
            {
                System.Net.ServicePointManager.SecurityProtocol =
                    System.Net.SecurityProtocolType.Tls12
                    | System.Net.SecurityProtocolType.Tls11
                    | System.Net.SecurityProtocolType.Tls;
            }
            catch { }
        }

        /// <summary>
        /// 返回按分类分组的推荐；每次调用发起一次 HTTP GET（缓存由 F 层负责）。
        /// HTTP 非 2xx 抛 InvalidOperationException("加载推荐失败：HTTP 状态码 ...")；
        /// 解析失败抛可读中文异常，不吞异常，便于上层显示原因。
        /// </summary>
        public List<WenxiCatalogGroup> Load()
        {
            string json;
            using (var req = new HttpRequestMessage(HttpMethod.Get, CatalogUrl))
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0");

                using (HttpResponseMessage resp = Client.SendAsync(req).GetAwaiter().GetResult())
                {
                    int code = (int)resp.StatusCode;
                    if (code < 200 || code >= 300)
                    {
                        throw new InvalidOperationException(
                            string.Format("加载推荐失败：HTTP 状态码 {0}（{1}）", code, resp.StatusCode));
                    }

                    json = resp.Content == null
                        ? ""
                        : resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
            }

            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException("加载推荐失败：服务端返回空响应");

            try
            {
                return Parse(json);
            }
            catch (InvalidOperationException)
            {
                throw; // 结构校验已给出中文原因，直接上抛。
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    string.Format("加载推荐失败：解析响应数据出错：{0}", ex.Message), ex);
            }
        }

        /// <summary>解析整包 catalog JSON → 分类分组列表。</summary>
        private static List<WenxiCatalogGroup> Parse(string json)
        {
            object parsed = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(json);

            var root = parsed as Dictionary<string, object>;
            if (root == null)
                throw new InvalidOperationException("加载推荐失败：响应不是合法的 JSON 对象");

            var categories = Get(root, "categories") as object[];
            if (categories == null)
                throw new InvalidOperationException("加载推荐失败：响应缺少 categories 数组");

            var groups = new List<WenxiCatalogGroup>();
            foreach (var categoryObj in categories)
            {
                var category = categoryObj as Dictionary<string, object>;
                if (category == null) continue;

                var group = new WenxiCatalogGroup();
                group.CategoryName = AsString(Get(category, "name"));
                group.Items = new List<WenxiCatalogItem>();

                var resources = Get(category, "resources") as object[];
                if (resources != null)
                {
                    foreach (var resourceObj in resources)
                    {
                        var resource = resourceObj as Dictionary<string, object>;
                        if (resource != null)
                            group.Items.Add(ToItem(resource));
                    }
                }

                groups.Add(group);
            }

            return groups;
        }

        /// <summary>单条 resource → WenxiCatalogItem。主链接/提取码：字段为空则回退 links[0]。</summary>
        private static WenxiCatalogItem ToItem(Dictionary<string, object> r)
        {
            string shareUrl = AsString(Get(r, "url"));
            string password = AsString(Get(r, "password"));

            var links = Get(r, "links") as object[];
            Dictionary<string, object> firstLink = null;
            if (links != null && links.Length > 0)
                firstLink = links[0] as Dictionary<string, object>;

            if (string.IsNullOrEmpty(shareUrl) && firstLink != null)
                shareUrl = AsString(Get(firstLink, "url"));
            if (string.IsNullOrEmpty(password) && firstLink != null)
                password = AsString(Get(firstLink, "password"));

            string cloudName = AsString(Get(r, "cloud_name"));

            return new WenxiCatalogItem
            {
                Title = AsString(Get(r, "title")),
                Description = AsString(Get(r, "description")),
                CoverUrl = AsString(Get(r, "cover_url")),
                Category = AsString(Get(r, "category")),
                CloudName = cloudName,
                ShareUrl = shareUrl,
                Password = password,
                DriveType = GuessDriveType(cloudName),
            };
        }

        /// <summary>按 cloud_name 粗判网盘类型：命中关键字返回固定英文标识，其他原样返回。</summary>
        private static string GuessDriveType(string cloudName)
        {
            string name = cloudName ?? "";
            if (name.IndexOf("夸克", StringComparison.OrdinalIgnoreCase) >= 0) return "quark";
            if (name.IndexOf("UC", StringComparison.OrdinalIgnoreCase) >= 0) return "uc";
            if (name.IndexOf("迅雷", StringComparison.OrdinalIgnoreCase) >= 0) return "xunlei";
            if (name.IndexOf("百度", StringComparison.OrdinalIgnoreCase) >= 0) return "baidu";
            if (name.IndexOf("阿里", StringComparison.OrdinalIgnoreCase) >= 0) return "ali";
            if (name.IndexOf("天翼", StringComparison.OrdinalIgnoreCase) >= 0) return "tianyi";
            if (name.IndexOf("115", StringComparison.OrdinalIgnoreCase) >= 0) return "115";
            if (name.IndexOf("123", StringComparison.OrdinalIgnoreCase) >= 0) return "123";
            return name;
        }

        private static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        private static string AsString(object o)
        {
            if (o == null || o is DBNull) return "";
            var s = o as string;
            if (s != null) return s;
            return o.ToString(); // number/bool 也转成字符串。
        }
    }
}
