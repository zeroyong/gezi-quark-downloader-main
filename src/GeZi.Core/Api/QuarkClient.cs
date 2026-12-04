// GeZi —— 夸克网盘下载器 (Quark netdisk downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Core.Api
{
    /// <summary>
    /// 分享凭证接口的结果：stoken + 分享标题。
    /// 标题默认是被分享文件夹的名字，用于「任务按文件夹分组」在分享子目录场景下兜底。
    /// </summary>
    public class ShareTokenInfo
    {
        public string Stoken { get; set; }
        public string Title { get; set; }
    }

    /// <summary>
    /// 夸克网页端公开接口客户端，等价于原 Python 核心里 QuarkClient 类的移植。
    /// Cookie 手动维护（与 Python 一样整串下发、按 Set-Cookie 增量合并），
    /// 不依赖 CookieContainer 的域名匹配，避免跨域 Cookie 丢失。
    /// JSON 用框架自带的 JavaScriptSerializer（零外部依赖，可离线编译）。
    /// </summary>
    public class QuarkClient : IDisposable
    {
        private readonly QuarkSession _session;
        private string _accountSig;

        private static readonly Random Rng = new Random();

        public QuarkClient(string cookie)
        {
            _session = new QuarkSession(cookie);
        }

        // ---------------- Cookie ----------------

        /// <summary>实时汇总的 Cookie 串（含服务端 Set-Cookie 更新后的最新值）。</summary>
        public string CookieStr => _session.BuildCookieString();

        /// <summary>登录态是否仍然存在（关键 Cookie __puus 是否在 jar 中）。</summary>
        public bool IsLoggedIn => _session.HasCookie(QuarkConstants.LoginCookieKey);

        public static Dictionary<string, string> ParseCookieDict(string s)
            => QuarkSession.ParseCookies(s);

        private static readonly string[] CookieDomains =
        {
            "https://pan.quark.cn", "https://drive-pc.quark.cn", "https://drive-m.quark.cn",
            "https://drive.quark.cn", "https://drive-h.quark.cn", "https://uop.quark.cn",
            "https://su.quark.cn", "https://quark.cn",
        };

        // ---------------- 底层请求 ----------------

        private Timer _keepAliveTimer;
        private readonly object _keepAliveLock = new object();

        /// <summary>
        /// 对外请求入口：在底层请求之上增加了 401/412 鉴权重试与重新校验。
        /// 遇到鉴权类状态码时，先做一次快速登录态校验；若 Cookie 仍有效则退避重试，
        /// 避免偶发风控/抖动导致的假性失效被误判为登录过期。
        /// </summary>
        private async Task<object> RequestAsync(HttpMethod method, string url,
            IDictionary<string, string> query = null, object body = null, int timeoutSeconds = 30)
        {
            int authRetry = 0;
            const int maxAuthRetry = 1;
            while (true)
            {
                try
                {
                    return await RequestCoreAsync(method, url, query, body, timeoutSeconds).ConfigureAwait(false);
                }
                catch (QuarkApiException ex) when (
                    (ex.HttpStatus == 401 || ex.HttpStatus == 412) && authRetry < maxAuthRetry)
                {
                    // ⚠️ 【2026-10-22 修复】**只对「真·登录态失效」做重登判定**。
                    //
                    //    夸克有些入口（实测 fr=android 打 drive-pc 域）会返回
                    //    401 + 非 JSON 密文 —— 这**不是**登录态问题。
                    //    旧代码在这里一律退避 + QuickValidateAsync，
                    //    校验通过后重试原请求，仍失败就抛「登录态已失效(401)」。
                    //    结果：用户明明登录正常，却被反复告知"请重新登录"，
                    //    而真实原因（该入口不适用 / 网关拦截）被彻底掩盖。
                    //
                    //    判定方式：带业务错误码的 JSON 401 才是真鉴权失败
                    //    （code 31001 "require login"）；
                    //    非 JSON 响应 ⇒ 服务端没按协议应答 ⇒ 直接如实抛出，不重试。
                    bool genuineAuth = ex.Code != null
                        || ex.Message.IndexOf("登录态已失效", StringComparison.Ordinal) >= 0
                        || ex.Message.IndexOf("被拦截(412)", StringComparison.Ordinal) >= 0;

                    if (!genuineAuth)
                    {
                        // 不是登录态问题 → 不退避、不重试，如实上抛
                        throw;
                    }

                    authRetry++;
                    // 鉴权退避：2–4 秒，避免紧接重试撞上风控窗口
                    await Task.Delay(2000 + Rng.Next(0, 2000)).ConfigureAwait(false);

                    bool stillValid = await QuickValidateAsync().ConfigureAwait(false);
                    if (!stillValid)
                    {
                        throw new QuarkApiException(
                            ex.HttpStatus == 401
                                ? "登录态已失效(401)，请重新登录"
                                : "请求被拦截(412)，登录态可能已失效，请重新登录",
                            ex.Code, ex.Status) { HttpStatus = ex.HttpStatus };
                    }
                    // Cookie 仍有效，重试原请求
                    continue;
                }
            }
        }

        /// <summary>纯底层请求，不处理鉴权重试。</summary>
        private async Task<object> RequestCoreAsync(HttpMethod method, string url,
            IDictionary<string, string> query = null, object body = null, int timeoutSeconds = 30)
        {
            if (query != null && query.Count > 0)
            {
                var sb = new StringBuilder(url);
                sb.Append(url.IndexOf('?') >= 0 ? '&' : '?');
                bool first = true;
                foreach (var kv in query)
                {
                    if (!first)
                        sb.Append('&');
                    sb.Append(Uri.EscapeDataString(kv.Key)).Append('=')
                      .Append(Uri.EscapeDataString(kv.Value ?? ""));
                    first = false;
                }
                url = sb.ToString();
            }

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                try
                {
                    // 会话层负责：补全标准浏览器请求头、节流、对 5xx/408/429 指数退避重试
                    using (var resp = await _session.SendWithRetryAsync(() =>
                    {
                        var req = new HttpRequestMessage(method, url);
                        QuarkSession.ApplyHeaders(req, url, api: true);
                        if (body != null)
                        {
                            var json = Serialize(body);
                            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                        }
                        return req;
                    }, 3, cts.Token).ConfigureAwait(false))
                    {
                        string raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        try
                        {
                            return Deserialize(raw);
                        }
                        catch (Exception)
                        {
                            // ⚠️ 【2026-10-22 修复】这里**不能**把「响应体不是 JSON」
                            //    一律翻译成「登录态已失效(401)」。
                            //
                            //    实测根因：夸克的某些入口（实测 `fr=android` 打
                            //    drive-pc.quark.cn 的 file/download）会返回
                            //    **HTTP 401 + 一段 base64 密文**（不是 JSON）。
                            //    旧代码在这里反序列化失败 → 直接套 AuthHint(401)
                            //    → 报「登录态已失效，请重新登录」，
                            //    而**登录态其实完全有效**（同一份 Cookie 下
                            //    account/info 正常返回昵称）。
                            //    更糟的是：取链接口会依次试 3 个入口，
                            //    这个坏入口排在最后，其错误会**覆盖**掉前面
                            //    「file not found(404)」这种真正有意义的错误，
                            //    用户于是什么真实原因都看不到，只看到一句误导的
                            //    「请重新登录」。
                            //
                            //    修法：只有当**响应体本身是 JSON**（说明服务端
                            //    确实在说「你没登录」）时才用鉴权文案；
                            //    响应体不是 JSON ⇒ 服务端根本没按 JSON 协议应答
                            //    （多半是网关/风控/坏入口），如实报原始状态码与片段。
                            bool bodyIsJson = LooksLikeJson(raw);
                            string hint = bodyIsJson ? AuthHint((int)resp.StatusCode) : null;

                            string detail = "HTTP " + (int)resp.StatusCode + ": " + resp.ReasonPhrase;
                            if (!bodyIsJson)
                            {
                                string snippet = Snippet(raw);
                                if (!string.IsNullOrEmpty(snippet))
                                    detail += "（响应非 JSON: " + snippet + "）";
                                detail += "。该响应不是服务端的标准 JSON 应答，"
                                        + "通常意味着请求打到了不适用的入口或被网关拦截，"
                                        + "并非登录态失效。";
                            }

                            throw new QuarkApiException(
                                hint ?? detail,
                                null, null, (int)resp.StatusCode);
                        }
                    }
                }
                catch (QuarkApiException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw new QuarkApiException("请求超时(" + timeoutSeconds + "s): " + url);
                }
                catch (Exception ex)
                {
                    throw new QuarkApiException("网络请求失败: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// 响应体看起来是不是 JSON（对象或数组）。
        ///
        /// <para>用于区分「服务端按 JSON 协议回了鉴权错误」与
        /// 「服务端回了非 JSON 的东西（密文/HTML/空）」——
        /// 后者绝不能翻译成"登录态失效"，否则会误导用户去重新登录。</para>
        /// </summary>
        private static bool LooksLikeJson(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            int i = 0;
            while (i < raw.Length && char.IsWhiteSpace(raw[i])) i++;
            if (i >= raw.Length) return false;
            char c = raw[i];
            return c == '{' || c == '[';
        }

        /// <summary>取响应体的可打印片段（给日志/错误文案用），过长截断。</summary>
        private static string Snippet(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder();
            foreach (char ch in raw)
            {
                if (sb.Length >= 60) break;
                sb.Append(ch < 32 || ch > 126 ? '.' : ch);
            }
            string s = sb.ToString();
            return raw.Length > sb.Length ? s + "…" : s;
        }

        /// <summary>把鉴权类状态码翻译成用户看得懂的提示，避免笼统报"请求失败"。</summary>
        private static string AuthHint(int code)
        {
            switch (code)
            {
                case 401:
                    return "登录态已失效(401)，请重新登录";
                case 403:
                    return "访问被拒绝(403)，可能是登录态失效或该操作需要更高权限";
                case 412:
                    return "请求被拦截(412)，请稍后重试；若持续出现请重新登录";
                case 429:
                    return "请求过于频繁(429)，已自动退避，请稍后再试";
                default:
                    return null;
            }
        }

        private static object Check(object res, string what = "接口")
        {
            var d = AsDict(res);
            if (d != null)
            {
                if (AsLong(Get(d, "status")) == 200 && AsLong(Get(d, "code")) == 0)
                    return res;
                string msg = AsString(Get(d, "message"));
                if (string.IsNullOrEmpty(msg))
                    msg = Serialize(res);
                if (msg.Length > 200)
                    msg = msg.Substring(0, 200);
                object code = Get(d, "code");
                object status = Get(d, "status");
                if (msg.Contains("user NOT real name"))
                    throw new QuarkApiException("账号未实名无法分享，请前往夸克官方进行实名", code, status);
                if (IsCapacityMessage(msg) || IsCapacityCode(code))
                    throw new QuarkApiException("网盘容量不足，无法完成转存（请清理网盘空间或减少选择文件）", code, status);
                throw new QuarkApiException("[" + what + "] " + msg, code, status);
            }
            throw new QuarkApiException("[" + what + "] 接口返回异常");
        }

        /// <summary>
        /// 判断一条接口消息是否为「网盘容量不足」。
        ///
        /// 对齐 Python 版 `_is_capacity_error`（匹配「容量」/「capacity」），
        /// 并额外补上夸克实际会返回的英文表述 —— 只匹配中文会漏掉一批。
        /// </summary>
        public static bool IsCapacityMessage(string msg)
        {
            if (string.IsNullOrEmpty(msg))
                return false;
            string m = msg.ToLowerInvariant();
            return msg.Contains("容量")
                || m.Contains("capacity")
                || m.Contains("storage is full")
                || m.Contains("not enough space")
                || m.Contains("space limit");
        }

        /// <summary>
        /// 夸克转存相关的容量不足业务码。取值为常见已知码 + 兜底文本判定，
        /// 宁可漏判（退化为普通报错）也不误判（把网络错误当容量问题去降级）。
        /// </summary>
        private static bool IsCapacityCode(object code)
        {
            long c = AsLong(code);
            // 23017 / 23018 是夸克"转存空间不足"族错误码（社区与同类项目常见取值）
            return c == 23017 || c == 23018;
        }

        // ---------------- 账号 ----------------

        /// <summary>
        /// 账号头像 URL。**探测**出来的（见 <see cref="PickAvatarUrl"/>），取不到为 null。
        /// </summary>
        public string AvatarUrl { get; private set; }

        /// <summary>
        /// 外部（Python 桥）拿到头像地址后回填。
        /// </summary>
        /// <remarks>
        /// 【为什么需要】`account/info` 挂在 `pan.quark.cn`，**.NET 连不上**（WAF 按
        /// ClientHello 指纹过滤），所以 <see cref="ValidateAsync"/> 永远走不到解析分支，
        /// 头像只能由 Python 桥取回后从外部塞进来。
        /// </remarks>
        public void SetAvatarUrl(string url)
        {
            if (!string.IsNullOrEmpty(url)) AvatarUrl = url;
        }

        /// <summary>
        /// 从 account/info 的返回里挑头像地址。
        /// </summary>
        /// <remarks>
        /// ⚠️ 夸克没有公开这个字段名 —— 实测（用真实账号请求 `account/info`）
        /// 字段叫 **`avatarUri`**，形如 `http://image.quark.cn/o/uop/...`。
        /// 这里仍保留多候选 + 兜底扫描，因为字段名可能随端/版本变化。
        /// 全都拿不到就返回 null —— 界面回退到"昵称首字"头像。
        /// </remarks>
        private static string PickAvatarUrl(Dictionary<string, object> data)
        {
            if (data == null) return null;

            string[] keys =
            {
                // 实测字段名（放第一位，命中就不用再扫）
                "avatarUri", "avatar_uri",
                "avatar", "avatar_url", "avatarUrl", "avatarurl",
                "headimg", "head_img", "headimgurl", "head_url", "headimg_url",
                "pic", "pic_url", "picurl", "icon", "icon_url",
                "user_avatar", "user_icon", "portrait", "photo", "photo_url",
                "figureurl", "figure_url",
            };
            foreach (var k in keys)
            {
                string v = AsString(Get(data, k));
                if (IsHttpUrl(v)) return v;
            }

            // 兜底：字段名可能不在候选表里 —— 扫一遍所有字符串值，
            // 挑"是 http 链接、且路径里带 avatar/head/pic"的那个。
            foreach (var kv in data)
            {
                string v = kv.Value as string;
                if (!IsHttpUrl(v)) continue;
                if (v.IndexOf("avatar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    v.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    v.IndexOf("portrait", StringComparison.OrdinalIgnoreCase) >= 0)
                    return v;
            }
            return null;
        }

        private static bool IsHttpUrl(string s)
        {
            return !string.IsNullOrEmpty(s) &&
                   (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    s.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        }

        public async Task<(bool ok, string nick)> ValidateAsync()
        {
            try
            {
                var res = await RequestAsync(HttpMethod.Get, QuarkConstants.AccountUrl,
                    new Dictionary<string, string> { { "fr", "pc" }, { "platform", "pc" } });
                var data = AsDict(Get(AsDict(res), "data"));
                if (data != null)
                {
                    string nick = AsString(Get(data, "nickname")) ?? "已登录用户";
                    string sig = AsStringOrNumber(Get(data, "id"))
                        ?? AsStringOrNumber(Get(data, "account_id"))
                        ?? AsStringOrNumber(Get(data, "uid"))
                        ?? AsStringOrNumber(Get(data, "user_id"))
                        ?? nick;
                    if (!string.IsNullOrEmpty(sig))
                        _accountSig = sig;
                    // 头像：能探测到就记下来，拿不到保持 null（界面回退首字头像）
                    var av = PickAvatarUrl(data);
                    if (!string.IsNullOrEmpty(av)) AvatarUrl = av;
                    return (true, nick);
                }
            }
            catch (QuarkApiException) { }
            catch (Exception) { }

            try
            {
                await ListDirAsync("0", 1).ConfigureAwait(false);
                return (true, "已登录用户");
            }
            catch (QuarkApiException ex)
            {
                return (false, ex.Message);
            }
        }

        public string AccountSig => _accountSig ?? "";

        // ---------------- 容量 ----------------

        public async Task<(long total, long used)> GetCapacityAsync()
        {
            try
            {
                var res = await RequestAsync(HttpMethod.Get, QuarkConstants.ApiBase + "/1/clouddrive/member",
                    new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" } });
                Check(res, "查询网盘容量");
                var data = AsDict(Get(AsDict(res), "data"));
                long total = Pick(data, "total_capacity", "secret_total_capacity", "total");
                long used = Pick(data, "use_capacity", "secret_use_capacity", "used_capacity", "used");
                if (total > 0)
                    return (total, used);
            }
            catch (Exception) { }
            return (0, 0);
        }

        private static long Pick(Dictionary<string, object> data, params string[] keys)
        {
            if (data == null)
                return 0;
            foreach (var k in keys)
            {
                var n = AsLong(Get(data, k));
                if (n > 0)
                    return n;
            }
            return 0;
        }

        // ---------------- 分享 ----------------

        public async Task<string> GetStokenAsync(string pwdId, string passcode = "")
        {
            return (await GetShareInfoAsync(pwdId, passcode)).Stoken;
        }

        /// <summary>
        /// 分享凭证 + 分享标题（2026-10-20 新增）。
        ///
        /// 【为什么要标题】分享链接可以带子目录（<c>#/list/share/&lt;fid&gt;</c>），
        /// 解析后直接进入那个目录。此时任务页的「文件夹分组」拿不到目录名
        /// （列表里只有它的子项），于是退回到「单独选择的文件」。
        /// 夸克分享的 title 默认就是**被分享文件夹的名字**，用它兜底最省一次请求。
        /// 该字段可能不存在（老版本/特殊分享）→ 返回空串，调用方按空处理。
        /// </summary>
        public async Task<ShareTokenInfo> GetShareInfoAsync(string pwdId, string passcode = "")
        {
            var res = await RequestAsync(HttpMethod.Post, QuarkConstants.ApiBase + "/1/clouddrive/share/sharepage/token",
                new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" } },
                new { pwd_id = pwdId, passcode = passcode });
            Check(res, "获取分享凭证");
            var data = Get(AsDict(res), "data");
            return new ShareTokenInfo
            {
                Stoken = AsString(Get(AsDict(data), "stoken")) ?? "",
                Title = AsString(Get(AsDict(data), "title")) ?? "",
            };
        }

        public async Task<List<QuarkFileEntry>> ShareDetailAsync(string pwdId, string stoken, string pdirFid)
        {
            var merged = new List<QuarkFileEntry>();
            int page = 1;
            while (page <= 200)
            {
                var query = new Dictionary<string, string>
                {
                    { "pr", "ucpro" }, { "fr", "pc" },
                    { "pwd_id", pwdId }, { "stoken", stoken }, { "pdir_fid", pdirFid },
                    { "force", "0" }, { "_page", page.ToString() }, { "_size", "50" },
                    { "_fetch_banner", "0" }, { "_fetch_share", "0" }, { "_fetch_total", "1" },
                    { "_sort", "file_type:asc,updated_at:desc" },
                    { "ver", "2" }, { "fetch_share_full_path", "0" },
                };
                var res = await RequestAsync(HttpMethod.Get, QuarkConstants.ApiBase + "/1/clouddrive/share/sharepage/detail", query);
                Check(res, "读取分享列表");
                var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
                int added = 0;
                if (list != null)
                {
                    foreach (var it in list)
                    {
                        merged.Add(Normalize(it, share: true));
                        added++;
                    }
                }
                long total = AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total"));
                if (added == 0 || (total > 0 && merged.Count >= total))
                    break;
                page++;
            }
            return merged;
        }

        /// <summary>
        /// 取某个分享目录**从根到它自己**的完整路径（2026-11-17 新增）。
        ///
        /// <para>【为什么需要】分享链接带 <c>#/list/share/&lt;fid&gt;</c> 时会直接空降到
        /// 深层目录，而面包屑依赖两条祖先链 —— 空降时它们是空的，于是只显示一层。</para>
        ///
        /// <para>【怎么拿到】接口的 <c>fetch_share_full_path=1</c> 参数会让
        /// <c>data</c> 里多出 <c>full_path</c> 数组，**一次请求**返回整条路径
        ///（实测：3 层目录返回 3 项，顺序为根下第一层 → 目标层）。
        /// 这比"从根 BFS 逐层下钻找目标"可靠得多 —— 后者在宽层分享里会因预算耗尽而失败。</para>
        ///
        /// <para>返回的列表**含目标层自己**（最后一项），调用方自己决定怎么切。</para>
        /// </summary>
        public async Task<List<GeZi.Core.Pan.PanPathNode>> ShareFullPathAsync(string pwdId, string stoken, string pdirFid)
        {
            var result = new List<GeZi.Core.Pan.PanPathNode>();
            if (string.IsNullOrEmpty(pwdId) || string.IsNullOrEmpty(stoken)) return result;

            var query = new Dictionary<string, string>
            {
                { "pr", "ucpro" }, { "fr", "pc" },
                { "pwd_id", pwdId }, { "stoken", stoken },
                { "pdir_fid", string.IsNullOrEmpty(pdirFid) ? "0" : pdirFid },
                { "force", "0" }, { "_page", "1" }, { "_size", "10" },
                { "_fetch_banner", "0" }, { "_fetch_share", "0" }, { "_fetch_total", "1" },
                { "_sort", "file_type:asc,updated_at:desc" },
                { "ver", "2" },
                { "fetch_share_full_path", "1" },     // ★ 关键：让接口带上完整路径
            };
            try
            {
                var res = await RequestAsync(HttpMethod.Get,
                    QuarkConstants.ApiBase + "/1/clouddrive/share/sharepage/detail", query);
                Check(res, "读取分享路径");
                var fp = AsArray(Get(AsDict(Get(AsDict(res), "data")), "full_path"));
                if (fp == null) return result;

                foreach (var it in fp)
                {
                    var d = AsDict(it);
                    if (d == null) continue;
                    string fid = AsString(Get(d, "fid")) ?? "";
                    string name = AsString(Get(d, "file_name")) ?? "";
                    if (string.IsNullOrEmpty(fid)) continue;
                    result.Add(new GeZi.Core.Pan.PanPathNode { Fid = fid, Name = name });
                }
            }
            catch
            {
                // 拿不到就当不支持 —— 调用方按"只有一层"显示，绝不让它影响解析主流程。
                result.Clear();
            }
            return result;
        }


        ///
        /// <para>【为什么需要】2026-10-22 用户实测反馈：转存路径下载的文件，
        /// 一旦把网盘里的**中转副本**删掉，续传就再也拿不到直链
        /// （"file not found"），而分享里的**源文件明明还在**。
        /// 根因是转存路径记下的是副本 fid，副本一删就死路一条。</para>
        ///
        /// <para>本方法用于兜底：源 fid 也拿不到时，按**文件名**在分享里找，
        /// 找到后用它的 share_fid_token 走**免转存**取链 —— 副本没了照样能下。</para>
        ///
        /// <para>⚠️ 深度上限 <paramref name="maxDirs"/>：大分享（几千文件）全量遍历
        /// 会打很多接口请求，因此限制遍历的目录数；超限返回 null（视为找不到）。</para>
        /// </summary>
        /// <returns>找到则返回条目（<see cref="QuarkFileEntry.Fid"/> / <see cref="QuarkFileEntry.Token"/>），
        /// 找不到返回 null。</returns>
        public Task<QuarkFileEntry> FindShareFileByNameAsync(
            string pwdId, string stoken, string fileName, int maxDirs = 200)
        {
            if (string.IsNullOrEmpty(fileName))
                return Task.FromResult<QuarkFileEntry>(null);
            return FindShareFileAsync(pwdId, stoken,
                e => string.Equals(e.Name, fileName, StringComparison.Ordinal), maxDirs);
        }

        /// <summary>
        /// 在分享里**按 fid** 全量定位一个文件（2026-10-22 新增）。
        ///
        /// <para>【为什么需要】<c>stoken</c> 过期后要重新取链，必须先拿到该文件的
        /// **新 share_fid_token**。正常做法是「从进入目录开始沿记录下来的相对路径
        /// 逐级下钻，到那一层按 fid 找」—— 但 <c>StartFid</c> / <c>ShareRelDir</c>
        /// 是 2026-10-20 才加的字段，**老任务里是 null**，路径信息等于没有：
        /// 程序只能在分享根目录找，文件在子目录里 → 永远找不到，
        /// 日志就是「自动重新解析分享也没有成功」（用户实测）。</para>
        ///
        /// <para>【本方法怎么救】<b>fid 在同一个分享内是不变的</b>（改名/移动都不变），
        /// 所以完全不需要知道路径 —— 从根目录广度优先遍历整个分享，按 fid 找到即可。
        /// 代价是多个目录的请求，但总比彻底失败强。</para>
        ///
        /// <para>⚠️ 深度上限 <paramref name="maxDirs"/>：大分享全量遍历会打很多请求，
        /// 因此限制遍历的目录数；超限返回 null（视为找不到）。</para>
        /// </summary>
        /// <returns>找到则返回条目（带可用的 <see cref="QuarkFileEntry.Token"/>），
        /// 找不到返回 null。</returns>
        public Task<QuarkFileEntry> FindShareFileByFidAsync(
            string pwdId, string stoken, string fid, int maxDirs = 400)
        {
            if (string.IsNullOrEmpty(fid))
                return Task.FromResult<QuarkFileEntry>(null);
            return FindShareFileAsync(pwdId, stoken,
                e => string.Equals(e.Fid, fid, StringComparison.Ordinal), maxDirs);
        }

        /// <summary>
        /// <see cref="FindShareFileByNameAsync"/> / <see cref="FindShareFileByFidAsync"/>
        /// 的共同实现：从分享根目录广度优先遍历，返回第一个满足条件且带 token 的文件。
        /// </summary>
        /// <param name="maxDirs">最多遍历多少个目录（防止大分享把请求数放大）。</param>
        private async Task<QuarkFileEntry> FindShareFileAsync(
            string pwdId, string stoken, Func<QuarkFileEntry, bool> pred, int maxDirs)
        {
            if (string.IsNullOrEmpty(pwdId) || string.IsNullOrEmpty(stoken) || pred == null)
                return null;

            var queue = new Queue<string>();
            queue.Enqueue("0");
            int visited = 0;

            while (queue.Count > 0 && visited < maxDirs)
            {
                string dir = queue.Dequeue();
                visited++;

                List<QuarkFileEntry> list;
                try
                {
                    list = await ShareDetailAsync(pwdId, stoken, dir).ConfigureAwait(false);
                }
                catch
                {
                    continue;   // 某个目录读不到就跳过，不影响其它分支
                }
                if (list == null) continue;

                foreach (var e in list)
                {
                    if (e.IsDir) { queue.Enqueue(e.Fid); continue; }
                    if (!string.IsNullOrEmpty(e.Token) && pred(e))
                        return e;
                }
            }
            return null;
        }

        /// <summary>目录的**一页**：条目 + 接口那边还有没有下一页。</summary>
        // 【2026-11-02 P1】原来的内嵌 DirPage 类已提升为顶层类型
        // （GeZi.Core.Models.DirPage）。分页读取是所有网盘共有的能力，
        // 内嵌在具体客户端里会让接口层无法表达它。
        // 本文件已 using GeZi.Core.Models，所以下面的 DirPage 指顶层类型。

        /// <summary>一次向接口要多少条。与原循环里写死的 50 一致。</summary>
        private const int DirPageSize = 50;

        /// <summary>
        /// 取分享目录的**一页**（page 从 1 开始）。
        ///
        /// 【为什么要有它】<see cref="ShareDetailAsync"/> 是"从第 1 页循环到第 200 页、
        /// 把整个目录攒完再返回"—— 一个几千项的分享点进去要等十几秒（用户实测反馈
        /// 「一开始点击加载会很卡顿」）。这个只取一页，由上层按需一页页地取。
        /// </summary>
        public async Task<DirPage> ShareDetailPageAsync(string pwdId, string stoken,
            string pdirFid, int page)
        {
            var query = new Dictionary<string, string>
            {
                { "pr", "ucpro" }, { "fr", "pc" },
                { "pwd_id", pwdId }, { "stoken", stoken }, { "pdir_fid", pdirFid },
                { "force", "0" }, { "_page", page.ToString() }, { "_size", DirPageSize.ToString() },
                { "_fetch_banner", "0" }, { "_fetch_share", "0" }, { "_fetch_total", "1" },
                { "_sort", "file_type:asc,updated_at:desc" },
                { "ver", "2" }, { "fetch_share_full_path", "0" },
            };
            var res = await RequestAsync(HttpMethod.Get,
                QuarkConstants.ApiBase + "/1/clouddrive/share/sharepage/detail", query);
            Check(res, "读取分享列表");
            var one = new DirPage();
            var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
            if (list != null)
            {
                foreach (var it in list)
                    one.Items.Add(Normalize(it, share: true));
            }
            one.HasMore = PageHasMore(AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total")),
                page, one.Items.Count);
            return one;
        }

        /// <summary>取自己网盘目录的一页（对应 <see cref="ListDirAsync"/> 的第 page 页）。</summary>
        public async Task<DirPage> ListDirPageAsync(string pdirFid, int page)
        {
            var query = new Dictionary<string, string>
            {
                { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" },
                { "pdir_fid", pdirFid }, { "_page", page.ToString() }, { "_size", DirPageSize.ToString() },
                { "_fetch_total", "1" }, { "_fetch_sub_dirs", "0" },
                { "_sort", "file_type:asc,updated_at:desc" },
                { "_fetch_full_path", "0" }, { "fetch_all_file", "1" },
                { "fetch_risk_file_name", "1" },
            };
            var res = await RequestAsync(HttpMethod.Get,
                QuarkConstants.ApiBase + "/1/clouddrive/file/sort", query);
            Check(res, "读取网盘列表");
            var one = new DirPage();
            var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
            if (list != null)
            {
                foreach (var it in list)
                    one.Items.Add(Normalize(it, share: false));
            }
            one.HasMore = PageHasMore(AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total")),
                page, one.Items.Count);
            return one;
        }

        /// <summary>
        /// 这一页之后还有没有：空页肯定没有；接口给了 _total 就按它判
        /// （已取条数 + 本页条数 是否达到总数）；没给 _total 时退化成"整页取满就当还有"。
        /// </summary>
        private static bool PageHasMore(long total, int page, int added)
        {
            if (added <= 0) return false;
            if (total > 0) return (long)(page - 1) * DirPageSize + added < total;
            return added >= DirPageSize;
        }

        public async Task<string> SaveShareAsync(IList<string> fidList, IList<string> tokenList,
            string toPdirFid, string pwdId, string stoken)
        {
            var query = new Dictionary<string, string>
            {
                { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" }, { "app", "clouddrive" },
                { "__dt", Rng.Next(60000, 300001).ToString() },
                { "__t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() },
            };
            var body = new
            {
                fid_list = fidList,
                fid_token_list = tokenList,
                to_pdir_fid = toPdirFid,
                pwd_id = pwdId,
                stoken = stoken,
                pdir_fid = "0",
                scene = "link",
            };
            var res = await RequestAsync(HttpMethod.Post, QuarkConstants.ApiBase + "/1/clouddrive/share/sharepage/save", query, body);
            Check(res, "转存");
            string taskId = AsString(Get(AsDict(Get(AsDict(res), "data")), "task_id"));
            if (string.IsNullOrEmpty(taskId))
                throw new QuarkApiException("转存接口未返回任务ID");
            return taskId;
        }

        public async Task<object> QueryTaskAsync(string taskId, int timeoutSeconds = 300)
        {
            int retry = 0;
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var query = new Dictionary<string, string>
                {
                    { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" },
                    { "task_id", taskId }, { "retry_index", retry.ToString() },
                    { "__dt", Rng.Next(60000, 300001).ToString() },
                    { "__t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() },
                };
                var res = await RequestAsync(HttpMethod.Get, QuarkConstants.ApiBase + "/1/clouddrive/task", query);
                Check(res, "查询转存任务");
                var data = AsDict(Get(AsDict(res), "data"));
                if (AsLong(Get(data, "status")) == 2)
                    return data;
                retry++;
                await Task.Delay(TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);
            }
            throw new QuarkApiException("转存任务超时");
        }

        /// <summary>转存一批分享文件到网盘并等待完成，返回转存后得到的新 fid 列表（顺序与输入一致）。</summary>
        public async Task<List<string>> SaveShareAndGetFidsAsync(IList<string> fidList, IList<string> tokenList,
            string toPdirFid, string pwdId, string stoken)
        {
            string taskId = await SaveShareAsync(fidList, tokenList, toPdirFid, pwdId, stoken).ConfigureAwait(false);
            var data = await QueryTaskAsync(taskId).ConfigureAwait(false);
            var fids = new List<string>();
            var saveAs = AsDict(Get(AsDict(data), "save_as"));
            var arr = AsArray(Get(saveAs, "save_as_top_fids"));
            if (arr != null)
            {
                foreach (var f in arr)
                {
                    if (f is string s && !string.IsNullOrEmpty(s))
                        fids.Add(s);
                }
            }
            return fids;
        }

        // ---------------- 我的网盘 ----------------

        public async Task<List<QuarkFileEntry>> ListDirAsync(string pdirFid, int maxPages = 40)
        {
            var merged = new List<QuarkFileEntry>();
            int page = 1;
            while (page <= maxPages)
            {
                var query = new Dictionary<string, string>
                {
                    { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" },
                    { "pdir_fid", pdirFid }, { "_page", page.ToString() }, { "_size", "50" },
                    { "_fetch_total", "1" }, { "_fetch_sub_dirs", "0" },
                    { "_sort", "file_type:asc,updated_at:desc" },
                    { "_fetch_full_path", "0" }, { "fetch_all_file", "1" },
                    { "fetch_risk_file_name", "1" },
                };
                var res = await RequestAsync(HttpMethod.Get, QuarkConstants.ApiBase + "/1/clouddrive/file/sort", query);
                Check(res, "读取网盘列表");
                var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
                int added = 0;
                if (list != null)
                {
                    foreach (var it in list)
                    {
                        merged.Add(Normalize(it, share: false));
                        added++;
                    }
                }
                long total = AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total"));
                if (added == 0 || (total > 0 && merged.Count >= total))
                    break;
                page++;
            }
            return merged;
        }

        public async Task<string> PathFidAsync(string path)
        {
            var res = await RequestAsync(HttpMethod.Post, QuarkConstants.ApiBase + "/1/clouddrive/file/info/path_list",
                new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" } },
                new { file_path = new[] { path }, @namespace = "0" });
            Check(res, "查询目录");
            var arr = AsArray(Get(AsDict(res), "data"));
            if (arr != null)
            {
                foreach (var it in arr)
                {
                    var d = AsDict(it);
                    if (d != null && AsString(Get(d, "file_path")) == path)
                        return AsString(Get(d, "fid"));
                }
            }
            return null;
        }

        public async Task<string> MkdirAsync(string path)
        {
            var res = await RequestAsync(HttpMethod.Post, QuarkConstants.ApiBase + "/1/clouddrive/file",
                new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" } },
                new { pdir_fid = "0", file_name = "", dir_path = path, dir_init_lock = false });
            Check(res, "创建文件夹");
            string fid = AsString(Get(AsDict(Get(AsDict(res), "data")), "fid"));
            if (string.IsNullOrEmpty(fid))
                throw new QuarkApiException("创建文件夹失败: 未返回目录ID");
            return fid;
        }

        /// <summary>
        /// 取我的网盘直链。
        /// 策略：把所有官方入口都问一遍（而不是"第一个能用就用"），
        /// 再把候选用 <see cref="LinkQuality"/> 打分，挑质量最好的一组返回。
        /// 多入口的意义：不同入口返回的直链对应不同 CDN 节点与签名，
        /// 择优能明显减少下载中途 403/断流。
        /// 只在"全部入口都失败"时才抛异常，单个入口失败不影响整体。
        /// </summary>
        public async Task<List<DownloadLink>> GetDownloadAsync(IList<string> fids)
        {
            var attempts = DownloadAttempts;

            object lastRes = null;
            QuarkApiException lastErr = null;
            List<DownloadLink> best = null;

            foreach (var q in attempts)
            {
                try
                {
                    var res = await RequestAsync(HttpMethod.Post,
                        QuarkConstants.ApiBase + "/1/clouddrive/file/download", q,
                        new { fids = fids }).ConfigureAwait(false);
                    Check(res, "获取直链");
                    var list = ParseDownloadData(Get(AsDict(res), "data"));
                    if (IsUsable(list))
                    {
                        lastRes = res;   // 留作兜底
                        if (best == null || TotalScore(list) > TotalScore(best))
                            best = list;
                    }
                    else
                    {
                        lastRes = res;
                    }
                }
                catch (QuarkApiException ex)
                {
                    // ⚠️ 【2026-10-22 修复】不要用"最后一个入口的错误"覆盖前面的。
                    //    旧代码 lastErr = ex.Message 会让**最后**那个入口的失败
                    //    盖掉前面更有信息量的失败（例如「文件不存在(404)」）。
                    //    现在保留**最有信息量的**那条：优先带业务错误码的、
                    //    其次 HTTP 状态码里语义最明确的（404/403/401）。
                    lastErr = PickBetterError(lastErr, ex);
                }
            }

            if (best != null)
                return best;
            if (lastRes != null)
            {
                var fallback = ParseDownloadData(Get(AsDict(lastRes), "data"));
                FillErrorReasonFromLastError(fallback, lastErr);
                return fallback;
            }
            throw new QuarkApiException(lastErr?.Message ?? "获取直链失败",
                lastErr?.Code, lastErr?.Status, lastErr?.HttpStatus);
        }

        /// <summary>
        /// 取直链要试的入口。
        ///
        /// <para>⚠️ 【2026-10-22 修复】**移除了 `fr=android` 这个入口**。
        /// 实测（2026-10-21，用真实账号 + 真实 fid）：打
        /// <c>drive-pc.quark.cn/1/clouddrive/file/download</c> 且带
        /// <c>fr=android</c> 时，服务端返回 **HTTP 401 + 一段 base64 密文**
        /// （不是 JSON）。这个入口对 PC 域根本不适用，却是"假登录态失效"的
        /// 头号来源：它排在尝试列表最后，失败信息会覆盖掉前面真正的错误。</para>
        ///
        /// <para>保留两个 PC 入口即可 —— 实测两者都能正常出链，
        /// 且 CDN 节点/签名不同，择优的价值不受影响。</para>
        /// </summary>
        private static readonly Dictionary<string, string>[] DownloadAttempts =
        {
            // 入口 1：PC 客户端入口（常规最优）
            new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" } },
            // 入口 2：网页端入口（CDN 选择策略可能不同）
            new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" }, { "entry", "ft" } },
        };

        /// <summary>
        /// 两个候选错误里挑**更有信息量的**那个。
        ///
        /// <para>排序依据（越靠前越优先）：
        /// ① 带业务错误码的（说明服务端明确告诉了我们原因，如"文件不存在"）；
        /// ② HTTP 404（对象不存在）；
        /// ③ HTTP 403（权限/签名问题）；
        /// ④ HTTP 401（登录态 —— 放最后，因为夸克有"非 JSON 假 401"的坏入口，
        ///    它出现在这里往往只是噪声，真因在别处）。</para>
        /// </summary>
        private static QuarkApiException PickBetterError(QuarkApiException current, QuarkApiException candidate)
        {
            if (candidate == null) return current;
            if (current == null) return candidate;
            return ErrorPriority(candidate) > ErrorPriority(current) ? candidate : current;
        }

        private static int ErrorPriority(QuarkApiException ex)
        {
            if (ex == null) return 0;
            // 带业务错误码 = 服务端明确给了原因，最具体
            if (ex.Code != null) return 100;
            string m = ex.Message ?? "";
            if (m.Contains("不存在") || m.Contains("not found")) return 90;
            if (m.Contains("403")) return 80;
            if (m.Contains("401")) return 70;
            if (m.Contains("412")) return 60;
            return 50;
        }

        public async Task<List<DownloadLink>> GetShareDownloadAsync(IList<string> fids, IList<string> tokens,
            string pwdId, string stoken)
        {
            var attempts = ShareDownloadAttempts;

            object lastRes = null;
            QuarkApiException lastErr = null;
            List<DownloadLink> best = null;

            foreach (var q in attempts)
            {
                try
                {
                    var res = await RequestAsync(HttpMethod.Post,
                        QuarkConstants.ApiBase + "/1/clouddrive/file/download", q,
                        new { fids = fids, fids_token = tokens, pwd_id = pwdId, stoken = stoken }).ConfigureAwait(false);
                    Check(res, "获取分享直链");
                    var list = ParseDownloadData(Get(AsDict(res), "data"));
                    if (IsUsable(list))
                    {
                        lastRes = res;
                        if (best == null || TotalScore(list) > TotalScore(best))
                            best = list;
                    }
                    else
                    {
                        lastRes = res;
                    }
                }
                catch (QuarkApiException ex)
                {
                    // 同 GetDownloadAsync：保留最有信息量的错误，不被最后一个入口覆盖
                    lastErr = PickBetterError(lastErr, ex);
                }
            }

            if (best != null)
                return best;
            if (lastRes != null)
            {
                var fallback = ParseDownloadData(Get(AsDict(lastRes), "data"));
                FillErrorReasonFromLastError(fallback, lastErr);
                return fallback;
            }
            throw new QuarkApiException(lastErr?.Message ?? "获取分享直链失败",
                lastErr?.Code, lastErr?.Status, lastErr?.HttpStatus);
        }

        /// <summary>
        /// 取分享直链要试的入口。
        ///
        /// <para>⚠️ 与 <see cref="DownloadAttempts"/> 一样，**移除了 `fr=android`**：
        /// 实测它对 drive-pc 域返回 401 + 非 JSON 密文，是"假登录态失效"的来源。</para>
        /// </summary>
        private static readonly Dictionary<string, string>[] ShareDownloadAttempts =
        {
            new Dictionary<string, string> { { "entry", "ft" }, { "fr", "pc" }, { "pr", "ucpro" } },
            new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" } },
        };

        /// <summary>一组直链的总质量分（各条之和），用于在多个入口结果间择优。</summary>
        private static long TotalScore(List<DownloadLink> list)
        {
            long sum = 0;
            if (list == null)
                return sum;
            foreach (var l in list)
            {
                int s = LinkQuality.Score(l?.DownloadUrl);
                sum += s < 0 ? 0 : s;
            }
            return sum;
        }

        /// <summary>判断一批直链结果是否"可用"：至少有一条带非空 URL 且长度合理。</summary>
        private static bool IsUsable(List<DownloadLink> list)
        {
            if (list == null || list.Count == 0)
                return false;
            foreach (var l in list)
            {
                if (!string.IsNullOrEmpty(l.DownloadUrl) && l.DownloadUrl.Length > 20)
                    return true;
            }
            return false;
        }

        private static List<DownloadLink> ParseDownloadData(object data)
        {
            var result = new List<DownloadLink>();
            var arr = AsArray(data);
            if (arr != null)
            {
                foreach (var it in arr)
                    result.Add(NormalizeDownload(it));
            }
            else
            {
                var d = AsDict(data);
                if (d != null)
                {
                    var list = AsArray(Get(d, "list"));
                    if (list != null)
                    {
                        foreach (var it in list)
                            result.Add(NormalizeDownload(it));
                    }
                    else
                    {
                        var files = AsArray(Get(d, "files"));
                        if (files != null)
                            foreach (var it in files)
                                result.Add(NormalizeDownload(it));
                        else
                            result.Add(NormalizeDownload(d));
                    }
                }
            }
            return result;
        }

        // ---------------- 上传（2026-11-10 新增）----------------

        /// <summary>
        /// 上传通道的通用投递口（供 <see cref="Upload.QuarkUploader"/> 回调使用）。
        ///
        /// <para>【为什么不让 Uploader 自己 new HttpClient】
        /// 走这里才能复用本类已经调好的会话：Cookie 域、浏览器头指纹、
        /// 5xx/408/429 退避重试、以及**服务端 Set-Cookie 的滚动合并**
        /// （<c>__puus</c> 会随请求更新，自己发请求拿不到这份更新，
        /// 上传几个文件后就可能变成"未登录"）。</para>
        ///
        /// <para>返回已反序列化的响应对象；HTTP 非 2xx 或响应不是 JSON 一律抛
        /// <see cref="QuarkApiException"/>，与其它接口保持一致。</para>
        /// </summary>
        /// <param name="url">完整接口地址。</param>
        /// <param name="body">请求体（会被序列化成 JSON）。</param>
        public async Task<Dictionary<string, object>> PostJsonForUploadAsync(string url, object body)
        {
            var res = await RequestAsync(HttpMethod.Post, url, null, body)
                .ConfigureAwait(false);
            return AsDict(res) ?? new Dictionary<string, object>();
        }

        // ---------------- 删除 / 回收站 / 分享 ----------------

        public async Task DeleteAsync(IList<string> fids)
        {
            var res = await RequestAsync(HttpMethod.Post, QuarkConstants.ApiBase + "/1/clouddrive/file/delete",
                new Dictionary<string, string> { { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" } },
                new { action_type = 2, filelist = fids, exclude_fids = new string[0] });
            Check(res, "删除文件");
        }

        public async Task PurgeRecycleAsync(IList<string> fids)
        {
            var fidset = new HashSet<string>(fids);
            var records = new List<string>();
            for (int page = 1; page <= 20; page++)
            {
                var res = await RequestAsync(HttpMethod.Get, QuarkConstants.ApiBase + "/1/clouddrive/file/recycle/list",
                    new Dictionary<string, string>
                    {
                        { "_page", page.ToString() }, { "_size", "50" },
                        { "pr", "ucpro" }, { "fr", "pc" }, { "uc_param_str", "" },
                    });
                Check(res, "读取回收站");
                var lst = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
                int cnt = 0;
                if (lst != null)
                {
                    foreach (var it in lst)
                    {
                        cnt++;
                        var d = AsDict(it);
                        string fid = d != null ? (AsString(Get(d, "fid")) ?? "") : "";
                        if (fidset.Contains(fid))
                        {
                            string rid = d != null ? AsString(Get(d, "record_id")) : null;
                            if (!string.IsNullOrEmpty(rid))
                                records.Add(rid);
                        }
                    }
                }
                if (cnt < 50)
                    break;
            }
            if (records.Count > 0)
            {
                var res = await RequestAsync(HttpMethod.Post, QuarkConstants.ApiBase + "/1/clouddrive/file/recycle/remove",
                    new Dictionary<string, string> { { "uc_param_str", "" }, { "fr", "pc" }, { "pr", "ucpro" } },
                    new { select_mode = 2, record_list = records });
                Check(res, "清理回收站");
            }
        }

        // ---------------- 归一化与 JSON 工具 ----------------

        private static QuarkFileEntry Normalize(object itObj, bool share)
        {
            var it = AsDict(itObj) ?? new Dictionary<string, object>();
            return new QuarkFileEntry
            {
                Fid = AsString(Get(it, "fid")) ?? "",
                // 网盘返回的 file_name 可能是 HTML 实体（实测 &amp;#39; 这种），
                // 不解码会让非法字符进入磁盘路径 → 建目录直接失败。见 FileNameSanitizer。
                Name = FileNameSanitizer.CleanFileName(AsString(Get(it, "file_name")) ?? ""),
                Size = AsLong(Get(it, "size")),
                IsDir = AsBool(Get(it, "dir")),
                Token = share ? (AsString(Get(it, "share_fid_token")) ?? "") : "",
                // 【2026-11-15】缩略图（图片/视频类文件才有）+ 修改时间（Unix 秒）。
                // 两个字段都是展示用：缩略图给文件列表左侧，日期给大小旁边那行。
                // 缺了不影响任何下载逻辑，所以用 Try 取、拿不到就是 null/0。
                Thumbnail = AsString(Get(it, "thumbnail")),
                UpdatedAt = GeZi.Core.Models.QuarkFileEntry.ParseUpdatedAt(it),
            };
        }

        private static DownloadLink NormalizeDownload(object itObj)
        {
            var it = AsDict(itObj);
            if (it == null)
                return new DownloadLink();
            string url = AsString(Get(it, "download_url")) ?? "";
            return new DownloadLink
            {
                Fid = AsString(Get(it, "fid")) ?? "",
                DownloadUrl = url,
                // 网盘返回的 file_name 可能是 HTML 实体（实测 &amp;#39; 这种），
                // 不解码会让非法字符进入磁盘路径 → 建目录直接失败。见 FileNameSanitizer。
                Name = FileNameSanitizer.CleanFileName(AsString(Get(it, "file_name")) ?? ""),
                Size = AsLong(Get(it, "size")),
                // 没 URL 时把 API 项里的真实原因透传出来（issue #5 根因修复）。
                ErrorReason = string.IsNullOrEmpty(url) ? ExtractErrorReason(it) : null,
            };
        }

        /// <summary>
        /// 从取直链接口的单个 data 项里提取「为什么没有 download_url」的真实原因。
        /// <para>提取顺序：常见文本字段（msg/message/error_msg/reason/tips/desc）→
        /// 布尔标志（need_vip/is_vip/risk_control/need_login）→ 非 0 的 code。
        /// 全都没有返回 null（让 UI 用通用兜底）。有 download_url 时无需调用。</para>
        /// <para>做成 public static 便于纯离线探针直接构造字典验证。</para>
        /// </summary>
        public static string ExtractErrorReason(object itemObj)
        {
            var it = AsDict(itemObj);
            if (it == null) return null;

            // ① 服务端给的具体描述字段（最具体，优先）
            string[] textKeys = { "msg", "message", "error_msg", "reason", "tips", "desc" };
            foreach (string k in textKeys)
            {
                string v = AsString(Get(it, k));
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }

            // ② 布尔标志 → 中文原因（字段为 true 时）
            if (AsBool(Get(it, "need_vip")) || AsBool(Get(it, "is_vip"))) return "需要会员";
            if (AsBool(Get(it, "risk_control"))) return "文件被风控";
            if (AsBool(Get(it, "need_login"))) return "需要登录";

            // ③ 非 0 的业务错误码
            object codeObj = Get(it, "code");
            if (codeObj != null)
            {
                string code = AsStringOrNumber(codeObj);
                if (!string.IsNullOrEmpty(code) && code != "0") return "code=" + code;
            }

            return null;
        }

        /// <summary>
        /// 兜底场景（API code==0 但没链接）下，把前一轮入口抛出的真实错误 lastErr 透传出来：
        /// 仅当整批结果**全部无 URL**时，给每个无 URL 项补上 ErrorReason（已提取到更具体原因的保留）。
        /// </summary>
        private static void FillErrorReasonFromLastError(List<DownloadLink> list, QuarkApiException lastErr)
        {
            if (list == null || list.Count == 0 || lastErr == null || string.IsNullOrEmpty(lastErr.Message))
                return;
            // 只要有一条能用就不算"全都没链接"，不污染正常结果。
            foreach (var l in list)
                if (!string.IsNullOrEmpty(l.DownloadUrl)) return;
            foreach (var l in list)
                if (l != null && string.IsNullOrEmpty(l.ErrorReason))
                    l.ErrorReason = lastErr.Message;
        }

        private static object Deserialize(string json)
            => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json);

        private static string Serialize(object o)
            => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(o);

        private static Dictionary<string, object> AsDict(object o)
            => o as Dictionary<string, object>;

        private static object[] AsArray(object o)
            => o as object[];

        private static object Get(Dictionary<string, object> d, string key)
        {
            if (d != null && d.TryGetValue(key, out var v))
                return v;
            return null;
        }

        private static string AsString(object o)
            => o as string;

        private static string AsStringOrNumber(object o)
        {
            if (o == null)
                return null;
            if (o is string s)
                return s;
            if (o is long || o is int || o is double || o is decimal || o is float)
                return Convert.ToString(o, CultureInfo.InvariantCulture);
            return null;
        }

        private static long AsLong(object o)
        {
            if (o == null)
                return 0;
            if (o is long)
                return (long)o;
            if (o is int)
                return (int)o;
            if (o is double)
                return (long)(double)o;
            if (o is decimal)
                return (long)(decimal)o;
            if (o is float)
                return (long)(float)o;
            if (o is string s)
            {
                long v;
                return long.TryParse(s, out v) ? v : 0;
            }
            return 0;
        }

        private static bool AsBool(object o)
        {
            if (o is bool b)
                return b;
            if (o is string s)
            {
                long v;
                if (long.TryParse(s, out v))
                    return v != 0;
                return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            }
            return AsLong(o) != 0;
        }

        // ---------------- 会话保活 ----------------

        /// <summary>
        /// 登录态保活：低频访问一个轻量接口，让服务端保持会话活跃，
        /// 避免长时间闲置后 Cookie 被回收导致下次操作直接失败。
        /// 由调用方按较长周期（如 5-10 分钟）触发，不要高频调用。
        /// </summary>
        public async Task<bool> KeepAliveAsync()
        {
            try
            {
                await ListDirAsync("0", 1).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>快速校验 __puus 是否仍然有效（轻量、短超时）。</summary>
        private async Task<bool> QuickValidateAsync()
        {
            try
            {
                await RequestCoreAsync(HttpMethod.Get, QuarkConstants.AccountUrl,
                    new Dictionary<string, string> { { "fr", "pc" }, { "platform", "pc" } },
                    null, 10).ConfigureAwait(false);
                return true;
            }
            catch (QuarkApiException ex) when (ex.HttpStatus == 401 || ex.HttpStatus == 412)
            {
                return false;
            }
            catch
            {
                // 网络波动时再用 ListDir 做一次交叉验证，不轻易误判失效
                try
                {
                    await RequestCoreAsync(HttpMethod.Get,
                        QuarkConstants.ApiBase + "/1/clouddrive/file/sort",
                        new Dictionary<string, string>
                        {
                            { "pr", "ucpro" }, { "fr", "pc" },
                            { "pdir_fid", "0" }, { "_page", "1" }, { "_size", "1" },
                        }, null, 10).ConfigureAwait(false);
                    return true;
                }
                catch (QuarkApiException ex2) when (ex2.HttpStatus == 401 || ex2.HttpStatus == 412)
                {
                    return false;
                }
                catch
                {
                    // 两次都因网络失败，保守视为仍有效，避免网络抖动误杀
                    return true;
                }
            }
        }

        /// <summary>启动后台保活心跳。周期带随机抖动，避免固定节奏被识别。</summary>
        public void StartKeepAlive(int intervalMinutes = 5)
        {
            lock (_keepAliveLock)
            {
                _keepAliveFails = 0;      // 重新开始保活 → 失败计数归零
                StopKeepAliveLocked();
                // 首次触发：interval 的 50%–100% 随机（避免所有实例同时心跳）
                int dueMs = (int)(intervalMinutes * 60 * 1000 * (0.5 + 0.5 * Rng.NextDouble()));
                int periodMs = intervalMinutes * 60 * 1000;
                _keepAliveTimer = new Timer(_ => { var __ = KeepAliveTickAsync(); },
                    null, dueMs, periodMs);
            }
        }

        /// <summary>停止后台保活心跳。</summary>
        public void StopKeepAlive()
        {
            lock (_keepAliveLock)
            {
                _keepAliveFails = 0;      // 重新开始保活 → 失败计数归零
                StopKeepAliveLocked();
            }
        }

        private void StopKeepAliveLocked()
        {
            _keepAliveTimer?.Dispose();
            _keepAliveTimer = null;
        }

        /// <summary>
        /// 保活心跳**连续失败**到阈值时触发一次 —— 登录态很可能已经失效。
        ///
        /// 【为什么现在要通知 UI】用户问「账号状态多久刷新一次」时发现：原来这里
        /// 失败**只静默记录**，于是登录真的过期了，界面还显示着昵称和绿色容量条，
        /// 用户完全不知道，直到某个操作撞到 401。现在会通知 UI 明确提示。
        ///
        /// ⚠️ 在**后台线程**上触发，订阅方必须自己切回 UI 线程。
        /// ⚠️ 只触发一次（随后停掉心跳），避免每 5 分钟骚扰一次。
        /// </summary>
        public event Action LoginExpired;

        /// <summary>连续失败几次才判定登录失效。单次失败可能只是网络抖动。</summary>
        private const int KeepAliveFailThreshold = 2;

        private int _keepAliveFails;

        private async Task KeepAliveTickAsync()
        {
            try
            {
                bool ok = await KeepAliveAsync().ConfigureAwait(false);
                if (ok)
                {
                    _keepAliveFails = 0;
                    return;
                }

                // ⚠️ 单次失败不算数：网络抖一下也会失败。连续 2 次才判定失效
                //    （与 ValidateAsync 里"两次都因网络失败保守视为仍有效"同一个思路）。
                _keepAliveFails++;
                if (_keepAliveFails >= KeepAliveFailThreshold)
                {
                    StopKeepAlive();      // 已经失效了就别再打了
                    try { LoginExpired?.Invoke(); } catch { }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            StopKeepAlive();
            _session?.Dispose();
        }
    }
}
