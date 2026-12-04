// GeZi —— 鸽子下载（真实分享链接有效性检测，替代 mock 随机）
//
// 平台分发：
//   * quark / uc —— 只读复用现有 QuarkClient.GetShareInfoAsync / UcClient.GetShareTokenAsync
//                   （拿 stoken 即证明分享可用；明确"分享不存在/已取消/提取码错误"才算 Bad）
//   * 其他平台   —— HttpClient GET 拉前 32KB 正文，套失效正则 / 风控关键词 / 状态码三态判定
//
// ⚠️ 三态语义红线：401 / 403 / 429 / 验证码 / 限流 / 超时 / 异常一律 Unknown。
//    Bad 会让 UI 阻止用户打开链接，误杀可用链接的代价远大于漏判，绝不把鉴权/风控判成 Bad。
//
// 保守语法：string.Format，无字符串插值 / null 传播，零 NuGet。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Support;

namespace GeZi.Core.Search
{
    /// <summary>链接健康度（Core 自己的枚举，绝不引用 WPF 层的 GeZi.LinkHealth）。</summary>
    public enum LinkHealthEx
    {
        Ok,
        Unknown,
        Bad
    }

    /// <summary>
    /// 真实的单条分享链接有效性检测。并发调度与 16s 总超时由 D 层负责，本类只管单条；
    /// 内部 HTTP 请求硬上限 6 秒。
    /// </summary>
    public static class ResourceLinkChecker
    {
        private const int HttpTimeoutSeconds = 6;
        private const int MaxBodyChars = 32768; // 只读正文前 32KB

        private const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        // 契约指定的失效正则（大小写不敏感）
        private static readonly Regex DeadLinkPattern = new Regex(
            @"(分享(链接|文件|内容)?|链接|文件|资源)(已经|被)?(不存在|取消|删除|失效|过期)|分享已关闭|share not found|file not found|share_id invalid",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 验证码 / 登录 / 安全验证 → 机器无法判定，必须 Unknown（绝不能 Bad）
        private static readonly string[] ChallengeKeywords =
        {
            "验证码", "安全验证", "人机验证", "请登录", "登录后查看", "登录失效", "重新登录",
            "访问验证", "滑动验证", "captcha", "human verification", "verify code",
            "sign in", "login required", "请稍后再试", "操作频繁", "访问过于频繁",
        };

        // 明确"分享不存在 / 已取消 / 提取码错误"——只有这类才允许 Bad
        private static readonly string[] BadShareKeywords =
        {
            "分享不存在", "分享已取消", "分享已删除", "分享已失效", "分享已过期",
            "链接不存在", "文件不存在", "资源不存在", "提取码错误", "提取码不正确",
            "提取码有误", "密码错误", "share not found", "file not found",
            "share_id invalid", "invalid passcode", "incorrect password",
        };

        // 鉴权 / 限流类状态码：一律 Unknown
        private static readonly int[] UnknownStatusCodes = { 401, 403, 405, 406, 408, 409, 412, 429, 500, 502, 503, 504 };

        // 每个 HttpClient 实例全进程复用，避免高并发下 socket 耗尽。
        private static readonly HttpClient SharedClient = CreateClient();

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                UseCookies = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            var client = new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds);
            return client;
        }

        /// <summary>检测单条链接。永不抛异常（除调用方主动取消），任何失败都收敛成 Unknown。</summary>
        public static async Task<LinkHealthEx> CheckAsync(string url, string password, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(url))
                return LinkHealthEx.Unknown;

            string host = ExtractHost(url);
            if (IsQuark(host))
                return await CheckQuarkAsync(url, password, ct).ConfigureAwait(false);
            if (IsUc(host))
                return await CheckUcAsync(url, password, ct).ConfigureAwait(false);
            return await CheckGenericAsync(url, ct).ConfigureAwait(false);
        }

        // ==================== quark / uc：复用现有 share token 探测 ====================

        private static async Task<LinkHealthEx> CheckQuarkAsync(string url, string password, CancellationToken ct)
        {
            var info = ShareUrlParser.Parse(url);
            if (string.IsNullOrEmpty(info.PwdId))
                return LinkHealthEx.Unknown; // 不是标准 /s/<pwd_id> 链接，不硬猜

            string passcode = ChoosePasscode(info.Passcode, password);
            try
            {
                // 复用：QuarkClient.GetShareInfoAsync —— QuarkClient.cs:499（GetStokenAsync:485 同链路）
                // 能拿到 stoken 就证明分享有效；拿不到时按错误文案/状态码三态分类。
                using (var client = new QuarkClient(""))
                {
                    var res = await client.GetShareInfoAsync(info.PwdId, passcode).ConfigureAwait(false);
                    if (res != null && !string.IsNullOrEmpty(res.Stoken))
                        return LinkHealthEx.Ok;
                }
                return LinkHealthEx.Unknown;
            }
            catch (QuarkApiException ex)
            {
                return ClassifyQuarkException(ex);
            }
            catch (Exception)
            {
                return LinkHealthEx.Unknown;
            }
        }

        private static async Task<LinkHealthEx> CheckUcAsync(string url, string password, CancellationToken ct)
        {
            var info = ShareUrlParser.Parse(url);
            if (string.IsNullOrEmpty(info.PwdId))
                return LinkHealthEx.Unknown;

            string passcode = ChoosePasscode(info.Passcode, password);
            try
            {
                // 复用：UcClient.GetShareTokenAsync —— UcClient.cs:398（带 CancellationToken）
                using (var client = new UcClient(""))
                {
                    var result = await client.GetShareTokenAsync(info.PwdId, passcode, ct).ConfigureAwait(false);
                    string stoken = result.Item1;
                    if (!string.IsNullOrEmpty(stoken))
                        return LinkHealthEx.Ok;
                }
                return LinkHealthEx.Unknown;
            }
            catch (QuarkApiException ex)
            {
                return ClassifyQuarkException(ex);
            }
            catch (OperationCanceledException)
            {
                throw; // 调用方主动取消必须原样上抛，让 D 层 generation 判断能生效
            }
            catch (Exception)
            {
                return LinkHealthEx.Unknown;
            }
        }

        /// <summary>
        /// 错误三态分类：先看 HTTP 状态码（401/403/429/5xx 一律 Unknown），
        /// 再看明确的"分享不存在/提取码错误"文案才算 Bad。
        /// ⚠️ 必须先判状态码再判文案：QuarkClient 会把非 JSON 401 的正文塞进 Message，
        ///    若先扫文案，含"过期/失效"的鉴权提示会被误判成 Bad。
        /// </summary>
        private static LinkHealthEx ClassifyQuarkException(QuarkApiException ex)
        {
            if (ex == null)
                return LinkHealthEx.Unknown;

            // D 层 generation 取消：原样上抛交给上层处理（这里用重抛，不做状态判定）
            if (ex.InnerException is OperationCanceledException)
                throw ex.InnerException;

            int http = ex.HttpStatus ?? 0;
            if (IsUnknownStatus(http))
                return LinkHealthEx.Unknown;

            string msg = ex.Message ?? "";
            string lower = msg.ToLowerInvariant();
            if (ContainsAny(msg, BadShareKeywords) || ContainsAny(lower, BadShareKeywords))
                return LinkHealthEx.Bad;

            // 业务层 code：夸克 22010/22011 族为"分享不存在/提取码错误"类（保守：仅在无风控状态时使用）
            string code = ex.Code == null ? "" : Convert.ToString(ex.Code, CultureInfo.InvariantCulture);
            if (code == "22010" || code == "22011")
                return LinkHealthEx.Bad;

            if (ContainsAny(msg, ChallengeKeywords) || ContainsAny(lower, ChallengeKeywords))
                return LinkHealthEx.Unknown;

            return LinkHealthEx.Unknown; // 网络异常、接口异常、拿不到 stoken 一律保守
        }

        // ==================== 其他平台：HTTP GET + 正文证据 ====================

        private static async Task<LinkHealthEx> CheckGenericAsync(string url, CancellationToken ct)
        {
            try
            {
                // 6 秒超时：HttpClient.Timeout 已设 6s，再用 CTS 串接调用方取消令牌。
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(HttpTimeoutSeconds));
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                        req.Headers.TryAddWithoutValidation("Accept",
                            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

                        using (var resp = await SharedClient.SendAsync(req,
                            HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false))
                        {
                            int status = (int)resp.StatusCode;
                            if (IsUnknownStatus(status))
                                return LinkHealthEx.Unknown; // 401/403/429/5xx → 绝不能 Bad
                            if (status < 200 || status >= 400)
                                return LinkHealthEx.Unknown;

                            string body = await ReadBodyAsync(resp, timeoutCts.Token).ConfigureAwait(false);
                            string lower = body == null ? "" : body.ToLowerInvariant();

                            // 先看风控/登录：即使正文里同时出现"失效"字样（如"登录已失效，请重新登录"），
                            // 也不能判 Bad，否则会把需要登录才能看的可用分享误杀。
                            if (ContainsAny(body, ChallengeKeywords) || ContainsAny(lower, ChallengeKeywords))
                                return LinkHealthEx.Unknown;

                            if (DeadLinkPattern.IsMatch(body))
                                return LinkHealthEx.Bad;

                            return LinkHealthEx.Ok; // 正文可读且无失效证据
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw; // 调用方主动取消 → 原样上抛
            }
            catch (Exception)
            {
                return LinkHealthEx.Unknown; // 超时 / DNS / TLS / 连接失败等全部 Unknown
            }
        }

        private static async Task<string> ReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
        {
            using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096))
            {
                var buffer = new char[8192];
                var sb = new StringBuilder();
                while (sb.Length < MaxBodyChars)
                {
                    int want = Math.Min(buffer.Length, MaxBodyChars - sb.Length);
                    int n = await reader.ReadAsync(buffer, 0, want).ConfigureAwait(false);
                    if (n <= 0) break;
                    sb.Append(buffer, 0, n);
                }
                return sb.ToString();
            }
        }

        // ==================== 工具 ====================

        private static string ChoosePasscode(string fromUrl, string supplied)
        {
            // URL 里带 ?pwd= 优先（ShareUrlParser 已解析），否则用参数传入的提取码
            return !string.IsNullOrEmpty(fromUrl) ? fromUrl : (supplied ?? "");
        }

        private static string ExtractHost(string url)
        {
            try
            {
                var uri = new Uri(url, UriKind.Absolute);
                return uri.Host ?? "";
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static bool IsQuark(string host)
        {
            return Contains(host, "quark.cn") || Contains(host, "quark.com");
        }

        private static bool IsUc(string host)
        {
            return Contains(host, "uc.cn") || Contains(host, "uc.com");
        }

        private static bool Contains(string s, string sub)
        {
            return !string.IsNullOrEmpty(s) &&
                   s.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ContainsAny(string text, IEnumerable<string> keywords)
        {
            if (string.IsNullOrEmpty(text) || keywords == null) return false;
            foreach (var kw in keywords)
            {
                if (!string.IsNullOrEmpty(kw) &&
                    text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsUnknownStatus(int code)
        {
            foreach (var c in UnknownStatusCodes)
            {
                if (c == code) return true;
            }
            return false;
        }
    }
}
