using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Web.Script.Serialization;

namespace GeZi.Core.Search
{
    /// <summary>
    /// 文析后端（pan.dr7786.top）真实 SSE 搜索客户端。
    /// 契约见 test/REAL_SEARCH_CONTRACT.md，接口签名逐字照做。
    /// </summary>
    public sealed class WenxiSearchClient
    {
        // 复用静态 HttpClient，避免每次搜索 new 导致 TIME_WAIT socket 耗尽。
        // UseProxy=false：GUI 环境下若系统代理(127.0.0.1:7897)对该域名不通，HttpClient 会永久挂起；
        // 直连实测可达，因此这里显式绕过代理。超时 25s：SSE 全量约 3~10s，超时即抛可读异常而非卡死。
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null,
        });

        static WenxiSearchClient()
        {
            Client.Timeout = TimeSpan.FromSeconds(25);
            // .NET Framework 4.8 在部分机器上仍可能协商到 TLS 1.0/SSLv3，
            // 对 pan.dr7786.top 的 HTTPS 会报「未能创建 SSL/TLS 安全通道」。
            // 显式启用 TLS 1.2（并保留低版本以兼容），与探针实测一致。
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
        /// 兼容旧调用：等价于 Search(keyword, 0, ct, onBatch)，即不限制服务端返回条数。
        /// </summary>
        public List<WenxiHit> Search(
            string keyword, System.Threading.CancellationToken ct,
            Action<IList<WenxiHit>> onBatch)
        {
            return Search(keyword, 0, ct, onBatch);
        }

        /// <summary>
        /// 一次完整搜索。results 按 SSE 批次通过 onBatch 回调「当前已累积的全部命中」，
        /// 完成（收到 complete 帧）后返回同一个累积列表。
        /// limit 透传给服务端 URL（0 表示不限制），其余行为与旧重载一致。
        /// </summary>
        public List<WenxiHit> Search(
            string keyword, int limit, System.Threading.CancellationToken ct,
            Action<IList<WenxiHit>> onBatch)
        {
            if (keyword == null) throw new ArgumentNullException("keyword");
            ct.ThrowIfCancellationRequested();

            string url = string.Format(
                "https://pan.dr7786.top/api/v1/search/stream?keyword={0}&scope=all&limit={1}&format=object",
                Uri.EscapeDataString(keyword), limit);

            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0");

                using (HttpResponseMessage resp = Client.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, ct).GetAwaiter().GetResult())
                {
                    // 契约：403 + body 含 HUMAN_VERIFICATION_REQUIRED → 可读中文错误。
                    if ((int)resp.StatusCode == 403)
                    {
                        string body = resp.Content == null
                            ? ""
                            : resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (body != null && body.IndexOf(
                                "HUMAN_VERIFICATION_REQUIRED", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            throw new InvalidOperationException(
                                "文析搜索需要人机验证，请稍后重试或到 pan.dr7786.top 完成验证。");
                        }
                        throw new InvalidOperationException(
                            string.Format("文析搜索被拒绝（HTTP 403）：{0}", body));
                    }

                    resp.EnsureSuccessStatusCode();

                    var all = new List<WenxiHit>();
                    using (Stream stream = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var sb = new StringBuilder();
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            ct.ThrowIfCancellationRequested();

                            if (line.Length == 0)
                            {
                                // 空行 → 一帧结束，触发解析。
                                if (sb.Length > 0)
                                {
                                    string frame = sb.ToString();
                                    sb.Length = 0;
                                    if (HandleFrame(frame, all, onBatch))
                                        break; // complete 帧，立即停止读取。
                                }
                                continue;
                            }

                            if (line.StartsWith("data:", StringComparison.Ordinal))
                            {
                                sb.Append(line.Substring(5).TrimStart());
                                sb.Append('\n');
                            }
                        }

                        // 流末尾若没有空行收尾，仍尝试处理残留帧。
                        if (sb.Length > 0)
                            HandleFrame(sb.ToString(), all, onBatch);
                    }

                    return all;
                }
            }
        }

        /// <summary>解析一帧 SSE JSON；返回 true 表示收到 complete，调用方应停止读取。</summary>
        private static bool HandleFrame(string json, List<WenxiHit> all, Action<IList<WenxiHit>> onBatch)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;

            object parsed;
            try
            {
                parsed = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                    .DeserializeObject(json);
            }
            catch
            {
                return false; // 非 JSON 帧（如注释/心跳）忽略。
            }

            var obj = parsed as Dictionary<string, object>;
            if (obj == null) return false;

            string type = AsString(Get(obj, "type"));

            if (string.Equals(type, "update", StringComparison.OrdinalIgnoreCase))
            {
                var results = Get(obj, "results") as object[];
                if (results != null)
                {
                    foreach (var item in results)
                    {
                        var h = item as Dictionary<string, object>;
                        if (h != null)
                            all.Add(ToHit(h));
                    }
                }
                if (onBatch != null)
                    onBatch(all); // 传「当前已累积的全部命中」快照引用。
                return false;
            }

            if (string.Equals(type, "complete", StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.Equals(type, "error", StringComparison.OrdinalIgnoreCase))
            {
                string msg = AsString(Get(obj, "message"));
                if (string.IsNullOrEmpty(msg)) msg = "文析搜索服务端返回错误";
                throw new InvalidOperationException(msg);
            }

            return false; // initial 等其它事件忽略。
        }

        private static WenxiHit ToHit(Dictionary<string, object> h)
        {
            return new WenxiHit
            {
                Id = AsString(Get(h, "id")),
                Title = AsString(Get(h, "title")),
                Url = AsString(Get(h, "url")),
                Password = AsString(Get(h, "password")),
                Description = AsString(Get(h, "description")),
                DriveType = AsString(Get(h, "drive_type")),
                CloudName = AsString(Get(h, "cloud_name")),
                SourceName = AsString(Get(h, "source_name")),
                OpenTicket = AsString(Get(h, "open_ticket")),
                PoolSupported = AsBool(Get(h, "pool_supported")),
            };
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

        private static bool AsBool(object o)
        {
            if (o == null || o is DBNull) return false;
            if (o is bool) return (bool)o;
            var s = o as string;
            if (s != null)
            {
                if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(s, "1")) return true;
                return false;
            }
            try { return Convert.ToDouble(o) != 0; }
            catch { return false; }
        }
    }
}
