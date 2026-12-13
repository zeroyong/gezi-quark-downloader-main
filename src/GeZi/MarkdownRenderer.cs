// GeZi —— README 可视化渲染器（2026-12，方案C：WebBrowser + HTML）
// 只做字符串处理，零 NuGet、零网络、零 WPF 依赖；输出可直接喂给 WebBrowser.NavigateToString。
//
// 【设计要点】见 test/MD_RENDER_CONTRACT.md §1/§2/§3/§6：
//   ① 标题/代码块/表格/列表/引用/分隔线走 Markdown 行扫描；
//   ② 内联 HTML 走白名单透传 + 属性过滤（script/iframe/on*/javascript: 一律剥离）；
//   ③ 相对图片/链接 → GitHubUrlBuilder.RawFileUrl → MirrorUrl（gh-proxy 加速）；
//   ④ 深色主题 CSS 内联，代码块更深底、表格边框、徽章白底衬、img max-width:100%。
// 【不做】图片下载/解码/缓存（webp 解码由 lead 另行拍板）——本文件保持纯同步。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GeZi.Core.GitHub;

namespace GeZi
{
    /// <summary>
    /// 把 README 的 Markdown + 内联 HTML 混排文本渲染成完整 HTML 文档。
    /// 纯同步、纯字符串处理，不访问网络、不依赖任何 WPF 类型。
    /// </summary>
    public static class MarkdownRenderer
    {
        // ====================================================================
        //  公开入口
        // ====================================================================

        /// <summary>
        /// 渲染入口。owner/repo/branch 来自 GitHub 仓库上下文；mirrorPrefix 来自设置里的 gh-proxy 前缀。
        /// </summary>
        public static string ToHtml(string markdown, string owner, string repo, string branch, string mirrorPrefix)
        {
            var ctx = new RenderContext(owner, repo, branch, mirrorPrefix);
            string body = RenderBlocks(markdown ?? "", ctx);
            return BuildDocument(body);
        }

        // ====================================================================
        //  URL 解析（契约 §2：相对路径 → raw → 镜像；绝对 URL 直连；锚点原样）
        // ====================================================================

        /// <summary>
        /// 公开给 UI/自检用的单条 URL 解析（与内部图片/链接渲染同一套规则）。
        /// </summary>
        public static string ResolveReadmeUrl(string src, string owner, string repo,
                                              string branch, string mirrorPrefix)
        {
            if (string.IsNullOrWhiteSpace(src)) return null;
            string s = HtmlDecode(src.Trim());
            if (s.Length == 0) return null;

            // 危险协议直接丢弃（安全红线）
            if (IsDangerousUrl(s)) return "#";

            // 绝对 URL / data URI / 锚点：直连，不套镜像
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("#", StringComparison.Ordinal))
                return s;

            // mailto 等其它带协议的 scheme 原样保留（不是 http 就不该走镜像）
            int colon = s.IndexOf(':');
            if (colon > 0 && colon < 32 && !char.IsWhiteSpace(s[0]))
                return s;

            // 相对路径：raw 直链（逐段转义、保留 /）+ gh-proxy 镜像前缀
            string raw = GitHubUrlBuilder.RawFileUrl(owner, repo, branch, s);
            return GitHubUrlBuilder.MirrorUrl(raw, mirrorPrefix);
        }

        private static bool IsDangerousUrl(string s)
        {
            if (s.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                // data:image/* 允许（徽章/内联图片），data:text/html / data:application/* 拒绝
                return !s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        // ====================================================================
        //  块级渲染（行扫描器）
        // ====================================================================

        private sealed class RenderContext
        {
            internal readonly string Owner, Repo, Branch, MirrorPrefix;
            internal RenderContext(string owner, string repo, string branch, string mirror)
            {
                Owner = owner; Repo = repo; Branch = branch; MirrorPrefix = mirror;
            }
            internal string Resolve(string src)
            {
                return ResolveReadmeUrl(src, Owner, Repo, Branch, MirrorPrefix);
            }
        }

        private static string RenderBlocks(string md, RenderContext ctx)
        {
            // 统一换行，避免 \r 残留在行尾干扰 ``` / --- 判定
            md = md.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = md.Split('\n');

            var sb = new StringBuilder(md.Length + 512);
            int i = 0;
            bool inHtmlBlock = false;

            while (i < lines.Length)
            {
                string line = lines[i];

                // ---------- HTML 块（<table>/<p>/<div>/<a>…</a> 多行混排） ----------
                // GitHub README 常见整段 HTML：从 <table>/<p align>/<div> 开始，
                // 直到闭标签或空行结束。整段交给白名单清洗器，保持表格/对齐结构。
                if (!inHtmlBlock && StartsHtmlBlock(line))
                {
                    var html = new StringBuilder();
                    int depth = 0;
                    while (i < lines.Length)
                    {
                        string h = lines[i];
                        html.Append(h).Append('\n');
                        depth += CountTag(h, "table") + CountTag(h, "div") + CountTag(h, "p");
                        depth -= CountCloseTag(h, "table") + CountCloseTag(h, "div") + CountCloseTag(h, "p");
                        i++;
                        // 单行 <p>…</p> / <b>…</b> 不必等到空行；多行 table/div 等闭合或空行
                        if (depth <= 0 && (h.Trim().Length == 0 || IsSelfClosedHtmlLine(h))) break;
                        if (depth <= 0 && i < lines.Length && IsBlank(lines[i])) break;
                    }
                    sb.Append(SanitizeHtmlBlock(html.ToString(), ctx)).Append('\n');
                    continue;
                }

                // ---------- 围栏代码块 ```lang … ``` ----------
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    string info = line.Trim().Substring(3).Trim();
                    i++;
                    var code = new StringBuilder();
                    while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                    {
                        code.Append(lines[i]).Append('\n');
                        i++;
                    }
                    if (i < lines.Length) i++;   // 跳过收尾 ```
                    sb.Append("<pre><code");
                    if (info.Length > 0)
                    {
                        string lang = info.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
                        sb.Append(" class=\"language-").Append(Attr(lang)).Append('"');
                    }
                    sb.Append('>').Append(Escape(code.ToString())).Append("</code></pre>\n");
                    continue;
                }

                // ---------- 标题 # / ## / ###（可带 # 闭合） ----------
                int hashes = 0;
                while (hashes < line.Length && line[hashes] == '#') hashes++;
                if (hashes >= 1 && hashes <= 6 && hashes < line.Length && line[hashes] == ' ')
                {
                    string text = line.Substring(hashes + 1).Trim();
                    if (text.EndsWith("###", StringComparison.Ordinal) && hashes >= 3)
                    {
                        int cut = text.LastIndexOf("###", StringComparison.Ordinal);
                        if (cut > 0) text = text.Substring(0, cut).TrimEnd();
                    }
                    string plain = StripInline(text);
                    string id = AnchorId(plain);
                    sb.Append("<h").Append(hashes.ToString(CultureInfo.InvariantCulture))
                      .Append(" id=\"").Append(Attr(id)).Append("\">")
                      .Append(Inline(text, ctx)).Append("</h").Append(hashes.ToString(CultureInfo.InvariantCulture))
                      .Append(">\n");
                    i++;
                    continue;
                }

                // ---------- 分隔线 --- / *** / ___ ----------
                string t = line.Trim();
                if (IsHorizontalRule(t))
                {
                    sb.Append("<hr />\n");
                    i++;
                    continue;
                }

                // ---------- GitHub 告警块 > [!TIP] / [!NOTE] / [!WARNING] … ----------
                if (t.StartsWith(">", StringComparison.Ordinal))
                {
                    var quote = new StringBuilder();
                    string firstKind = null;
                    while (i < lines.Length && lines[i].TrimStart().StartsWith(">", StringComparison.Ordinal))
                    {
                        string q = lines[i].TrimStart().Substring(1).TrimStart();
                        string kind = ParseAlertKind(q);
                        if (kind != null && firstKind == null) firstKind = kind;
                        if (kind != null) q = StripAlertMarker(q);
                        quote.Append(Inline(q, ctx)).Append('\n');
                        i++;
                    }
                    if (firstKind != null)
                        sb.Append("<blockquote class=\"github-alert alert-").Append(Attr(firstKind.ToLowerInvariant()))
                          .Append("\"><p class=\"alert-title\">").Append(AlertTitle(firstKind))
                          .Append("</p>").Append(quote).Append("</blockquote>\n");
                    else
                        sb.Append("<blockquote>").Append(quote).Append("</blockquote>\n");
                    continue;
                }

                // ---------- 表格 |a|b| + |---|---| ----------
                if (t.StartsWith("|", StringComparison.Ordinal) && i + 1 < lines.Length &&
                    IsTableSeparator(lines[i + 1].Trim()))
                {
                    string[] head = SplitTableRow(t);
                    i += 2;
                    sb.Append("<table><thead><tr>");
                    foreach (string c in head)
                        sb.Append("<th>").Append(Inline(c, ctx)).Append("</th>");
                    sb.Append("</tr></thead><tbody>\n");
                    while (i < lines.Length && lines[i].Trim().StartsWith("|", StringComparison.Ordinal))
                    {
                        string[] cells = SplitTableRow(lines[i].Trim());
                        sb.Append("<tr>");
                        foreach (string c in cells)
                            sb.Append("<td>").Append(Inline(c, ctx)).Append("</td>");
                        sb.Append("</tr>\n");
                        i++;
                    }
                    sb.Append("</tbody></table>\n");
                    continue;
                }

                // ---------- 列表 - / * / + / 1. ----------
                ListMarker marker = ParseListMarker(t);
                if (marker != null)
                {
                    string tag = marker.Ordered ? "ol" : "ul";
                    sb.Append('<').Append(tag).Append(">\n");
                    while (i < lines.Length)
                    {
                        ListMarker m = ParseListMarker(lines[i].Trim());
                        if (m == null || m.Ordered != marker.Ordered) break;
                        sb.Append("<li>").Append(Inline(m.Text, ctx)).Append("</li>\n");
                        i++;
                    }
                    sb.Append("</").Append(tag).Append(">\n");
                    continue;
                }

                // ---------- 空行 ----------
                if (IsBlank(line)) { i++; continue; }

                // ---------- 普通段落：把连续的 Markdown 正文行并成一段 ----------
                var para = new StringBuilder();
                while (i < lines.Length && IsParagraphLine(lines[i]))
                {
                    if (para.Length > 0) para.Append('\n');
                    para.Append(lines[i].Trim());
                    i++;
                }
                if (para.Length == 0) { i++; continue; }
                sb.Append("<p>").Append(Inline(para.ToString(), ctx)).Append("</p>\n");
            }

            return sb.ToString();
        }

        // ====================================================================
        //  内联渲染：粗体/斜体/删除线/链接/图片/行内代码 + HTML 白名单
        // ====================================================================

        private static string Inline(string s, RenderContext ctx)
        {
            if (string.IsNullOrEmpty(s)) return "";

            // 先抽出行内代码 `code`，占位保护（代码内容不做 Markdown 强调解析）
            var stash = new List<string>();
            s = RegexLikeReplace(s, "`", delegate(string inner)
            {
                stash.Add("<code>" + Escape(inner) + "</code>");
                return "\u0001" + (stash.Count - 1).ToString(CultureInfo.InvariantCulture) + "\u0001";
            });

            // 图片 ![alt](url) —— 必须先于链接 [text](url) 处理
            s = ReplaceBracket(s, "![", delegate(string alt, string url)
            {
                string resolved = ctx.Resolve(url);
                if (resolved == null) return Escape(alt);
                var b = new StringBuilder();
                b.Append("<img src=\"").Append(Attr(resolved)).Append("\" alt=\"").Append(Attr(alt))
                 .Append("\" style=\"max-width:100%;height:auto\" />");
                return b.ToString();
            });

            // 链接 [text](url)
            s = ReplaceBracket(s, "[", delegate(string text, string url)
            {
                string resolved = ctx.Resolve(url);
                if (resolved == null) return Escape(text);
                return "<a href=\"" + Attr(resolved) + "\" target=\"_blank\" rel=\"noopener noreferrer\">"
                     + Inline(text, ctx) + "</a>";
            });

            // 粗体 **text** / __text__，删除线 ~~text~~，斜体 *text* / _text_
            s = ReplacePairs(s, "**", "<strong>", "</strong>");
            s = ReplacePairs(s, "__", "<strong>", "</strong>");
            s = ReplacePairs(s, "~~", "<del>", "</del>");
            s = ReplacePairs(s, "*", "<em>", "</em>");
            s = ReplacePairs(s, "_", "<em>", "</em>");

            // 把占位符换回代码（在 HTML 转义之前，确保 <code> 标签本身不被转义）
            for (int k = 0; k < stash.Count; k++)
                s = s.Replace("\u0001" + k.ToString(CultureInfo.InvariantCulture) + "\u0001", stash[k]);

            // 行内 HTML：白名单标签保留，其余转义；属性过滤 + 危险协议剥离
            s = SanitizeInlineHtml(s, ctx);

            // 裸文本中的 < > & 转义（白名单标签已在上一步标记保护）
            return EscapeTextPreservingTags(s);
        }

        // ---------- 白名单 HTML 清洗 ----------

        private static readonly HashSet<string> AllowedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "p", "div", "span", "table", "thead", "tbody", "tr", "td", "th",
            "a", "img", "b", "strong", "sub", "sup", "i", "em", "del", "s", "u",
            "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6",
            "ul", "ol", "li", "blockquote", "pre", "code", "center", "small",
        };

        private static readonly HashSet<string> DroppedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "script", "iframe", "object", "embed", "form", "input", "button",
            "style", "link", "meta", "base", "svg", "math", "video", "audio", "frame", "frameset",
        };

        /// <summary>
        /// 清洗一段内联 HTML：白名单标签原样保留（属性过滤），其它标签转义成文本，
        /// 整个 script/iframe 区块连同内容一起丢弃。
        /// </summary>
        private static string SanitizeInlineHtml(string s, RenderContext ctx)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 64);
            int i = 0;
            while (i < s.Length)
            {
                int lt = s.IndexOf('<', i);
                if (lt < 0) { sb.Append(s.Substring(i)); break; }
                sb.Append(s.Substring(i, lt - i));

                int gt = s.IndexOf('>', lt + 1);
                if (gt < 0) { sb.Append(Escape("<")); i = lt + 1; continue; }
                string rawTag = s.Substring(lt + 1, gt - lt - 1);
                string tagName = TagNameOf(rawTag);

                if (DroppedTags.Contains(tagName))
                {
                    // 丢弃整个块（含内容），避免 script 正文泄露成可见文本
                    string close = "</" + tagName + ">";
                    int end = s.IndexOf(close, gt + 1, StringComparison.OrdinalIgnoreCase);
                    if (end >= 0) { i = end + close.Length; continue; }
                    i = gt + 1;
                    continue;
                }

                if (AllowedTags.Contains(tagName))
                {
                    // 关闭标签 </td> / </table> 等：原样输出闭合标签，绝不能当成开始标签重建
                    //（否则 <td>x<td> 结构错乱，表格/链接嵌套全乱）
                    if (rawTag.StartsWith("/", StringComparison.Ordinal))
                    {
                        sb.Append("</").Append(tagName).Append('>');
                        i = gt + 1;
                        continue;
                    }
                    bool skipped;
                    string rebuilt = RebuildTag(tagName, rawTag, ctx,
                        IsVoidTag(tagName), out skipped);
                    if (skipped) { i = gt + 1; continue; }   // 危险属性整标签丢弃
                    sb.Append(rebuilt);
                    i = gt + 1;
                    continue;
                }

                // 未知标签（含 </xxx> 关闭标签）：转义成文本，绝不原样输出
                sb.Append(Escape("<")).Append(Escape(rawTag)).Append(Escape(">"));
                i = gt + 1;
            }
            return sb.ToString();
        }

        /// <summary>多行 HTML 块：逐行清洗，保持结构（table/div 的对齐属性保留）。</summary>
        private static string SanitizeHtmlBlock(string html, RenderContext ctx)
        {
            // 先整体按标签切一遍；这里复用 SanitizeInlineHtml，它已能保留换行外的标签结构。
            // 由 RenderBlocks 逐行喂入，逐行清洗后重新拼回换行。
            string[] lines = html.Replace("\r\n", "\n").Split('\n');
            var sb = new StringBuilder();
            foreach (string line in lines)
            {
                sb.Append(SanitizeInlineHtml(line, ctx)).Append('\n');
            }
            return sb.ToString();
        }

        private static bool IsVoidTag(string tag)
        {
            return tag.Equals("br", StringComparison.OrdinalIgnoreCase) ||
                   tag.Equals("hr", StringComparison.OrdinalIgnoreCase) ||
                   tag.Equals("img", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>重建白名单标签：只保留 src/href/width/height/align/alt/class/id 属性。</summary>
        private static string RebuildTag(string tag, string rawTag, RenderContext ctx, bool selfClose, out bool skipped)
        {
            skipped = false;
            var attrs = ParseAttributes(rawTag);
            var sb = new StringBuilder();
            sb.Append('<').Append(tag);

            foreach (var kv in attrs)
            {
                string key = kv.Key;
                string val = kv.Value ?? "";

                // 安全红线：on* 事件属性、style 属性（可含 expression()）、srcdoc 一律丢弃
                if (key.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("srcdoc", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("formaction", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (key.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("href", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsDangerousUrl(val.Trim())) { skipped = true; return ""; }
                    string resolved = ctx.Resolve(val);
                    if (resolved == null) continue;
                    sb.Append(' ').Append(key.ToLowerInvariant()).Append("=\"").Append(Attr(resolved)).Append('"');
                    if (key.Equals("href", StringComparison.OrdinalIgnoreCase))
                        sb.Append(" target=\"_blank\" rel=\"noopener noreferrer\"");
                    continue;
                }

                if (key.Equals("width", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("height", StringComparison.OrdinalIgnoreCase))
                {
                    // 数字宽高原样保留（如 width="960"、width="100%"）
                    if (IsSafeDimension(val))
                        sb.Append(' ').Append(key.ToLowerInvariant()).Append("=\"").Append(Attr(val)).Append('"');
                    continue;
                }

                if (key.Equals("align", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("alt", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("valign", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(' ').Append(key.ToLowerInvariant()).Append("=\"").Append(Attr(val)).Append('"');
                    continue;
                }

                // class/id 仅保留白名单值（告警块 class 由生成器写死，这里防外部注入）
                if (key.Equals("class", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("id", StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (selfClose) sb.Append(" />");
            else sb.Append('>');
            return sb.ToString();
        }

        // ====================================================================
        //  小工具
        // ====================================================================

        private static string TagNameOf(string rawTag)
        {
            if (rawTag.StartsWith("/", StringComparison.Ordinal)) rawTag = rawTag.Substring(1).TrimStart();
            int i = 0;
            while (i < rawTag.Length && (char.IsLetterOrDigit(rawTag[i]) || rawTag[i] == '-')) i++;
            return rawTag.Substring(0, i).ToLowerInvariant();
        }

        private static List<KeyValuePair<string, string>> ParseAttributes(string rawTag)
        {
            var list = new List<KeyValuePair<string, string>>();
            int i = 0;
            while (i < rawTag.Length)
            {
                while (i < rawTag.Length && char.IsWhiteSpace(rawTag[i])) i++;
                if (i >= rawTag.Length || rawTag[i] == '/') break;
                int ks = i;
                while (i < rawTag.Length && (char.IsLetterOrDigit(rawTag[i]) || rawTag[i] == '-' || rawTag[i] == '_')) i++;
                if (i == ks) { i++; continue; }
                string key = rawTag.Substring(ks, i - ks);
                while (i < rawTag.Length && char.IsWhiteSpace(rawTag[i])) i++;
                string val = "";
                if (i < rawTag.Length && rawTag[i] == '=')
                {
                    i++;
                    while (i < rawTag.Length && char.IsWhiteSpace(rawTag[i])) i++;
                    if (i < rawTag.Length && (rawTag[i] == '"' || rawTag[i] == '\''))
                    {
                        char q = rawTag[i++];
                        int vs = i;
                        while (i < rawTag.Length && rawTag[i] != q) i++;
                        val = rawTag.Substring(vs, Math.Max(0, i - vs));
                        if (i < rawTag.Length) i++;
                    }
                    else
                    {
                        int vs = i;
                        while (i < rawTag.Length && !char.IsWhiteSpace(rawTag[i])) i++;
                        val = rawTag.Substring(vs, i - vs);
                    }
                }
                list.Add(new KeyValuePair<string, string>(key, val));
            }
            return list;
        }

        private static bool IsSafeDimension(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return false;
            string s = v.Trim();
            if (s.EndsWith("%", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1);
            foreach (char c in s) if (!char.IsDigit(c)) return false;
            return s.Length > 0;
        }

        private static int CountTag(string line, string tag)
        {
            int n = 0, i = 0;
            string open = "<" + tag;
            while ((i = line.IndexOf(open, i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int after = i + open.Length;
                if (after == line.Length || char.IsWhiteSpace(line[after]) || line[after] == '>' || line[after] == '/') n++;
                i = after;
            }
            return n;
        }

        private static int CountCloseTag(string line, string tag)
        {
            int n = 0, i = 0;
            string close = "</" + tag;
            while ((i = line.IndexOf(close, i, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                n++; i += close.Length;
            }
            return n;
        }

        private static bool StartsHtmlBlock(string line)
        {
            string t = line.TrimStart();
            if (t.Length < 2 || t[0] != '<') return false;
            if (t.StartsWith("<!--", StringComparison.Ordinal)) return false;
            if (DroppedTags.Contains(TagNameOf(t.Substring(1)))) return false;
            string name = TagNameOf(t.Substring(1));
            // 块级 HTML：table / div / p（align=center）/ center / blockquote
            return name == "table" || name == "div" || name == "p" ||
                   name == "center" || name == "blockquote" || name == "h1" ||
                   name == "h2" || name == "h3" || name == "pre";
        }

        private static bool IsSelfClosedHtmlLine(string line)
        {
            string t = line.Trim();
            if (t.Length == 0) return false;
            // 单行 <p>…</p> / <div>…</div> / <b>…</b> 等
            foreach (string tag in new[] { "p", "div", "span", "b", "sub", "center", "blockquote" })
            {
                string close = "</" + tag + ">";
                if (t.StartsWith("<" + tag, StringComparison.OrdinalIgnoreCase) &&
                    t.EndsWith(close, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsHorizontalRule(string t)
        {
            if (t.Length < 3) return false;
            char c = t[0];
            if (c != '-' && c != '*' && c != '_') return false;
            int n = 0;
            foreach (char ch in t) if (ch == c) n++; else if (ch != ' ' && ch != '\t') return false;
            return n >= 3;
        }

        private static bool IsTableSeparator(string t)
        {
            if (!t.StartsWith("|", StringComparison.Ordinal)) return false;
            bool anyDash = false;
            foreach (char c in t)
            {
                if (c == '-') anyDash = true;
                else if (c != '|' && c != ':' && c != ' ' && c != '\t') return false;
            }
            return anyDash;
        }

        private static string[] SplitTableRow(string line)
        {
            string t = line.Trim();
            if (t.StartsWith("|", StringComparison.Ordinal)) t = t.Substring(1);
            if (t.EndsWith("|", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1);
            return t.Split('|');
        }

        private sealed class ListMarker
        {
            internal bool Ordered;
            internal string Text;
        }

        private static ListMarker ParseListMarker(string t)
        {
            if (t.Length < 2) return null;
            if (t[0] == '-' || t[0] == '*' || t[0] == '+')
            {
                if (t[1] == ' ' || t[1] == '\t')
                    return new ListMarker { Ordered = false, Text = t.Substring(2).Trim() };
            }
            int i = 0;
            while (i < t.Length && char.IsDigit(t[i])) i++;
            if (i > 0 && i + 1 < t.Length && (t[i] == '.' || t[i] == ')') && t[i + 1] == ' ')
                return new ListMarker { Ordered = true, Text = t.Substring(i + 2).Trim() };
            return null;
        }

        private static string ParseAlertKind(string q)
        {
            if (!q.StartsWith("[!", StringComparison.Ordinal)) return null;
            int end = q.IndexOf(']');
            if (end < 3) return null;
            string kind = q.Substring(2, end - 2).Trim();
            if (kind.Equals("TIP", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("NOTE", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("IMPORTANT", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("WARNING", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("CAUTION", StringComparison.OrdinalIgnoreCase))
                return kind.ToUpperInvariant();
            return null;
        }

        private static string StripAlertMarker(string q)
        {
            int end = q.IndexOf(']');
            if (end < 0) return q;
            string rest = q.Substring(end + 1).TrimStart();
            if (rest.StartsWith("**", StringComparison.Ordinal) && rest.EndsWith("**", StringComparison.Ordinal))
                return rest.Substring(2, rest.Length - 4);
            return rest;
        }

        private static string AlertTitle(string kind)
        {
            switch (kind)
            {
                case "TIP": return "提示";
                case "NOTE": return "说明";
                case "IMPORTANT": return "重要";
                case "WARNING": return "警告";
                case "CAUTION": return "注意";
                default: return kind;
            }
        }

        private static bool IsBlank(string line) { return line.Trim().Length == 0; }

        private static bool IsParagraphLine(string line)
        {
            if (IsBlank(line)) return false;
            string t = line.TrimStart();
            if (t[0] == '<' || t[0] == '#' || t[0] == '>' || t[0] == '|' || t[0] == '`') return false;
            if (IsHorizontalRule(t) || ParseListMarker(t) != null) return false;
            return true;
        }

        private static string AnchorId(string plain)
        {
            var sb = new StringBuilder();
            bool lastDash = false;
            foreach (char c in (plain ?? "").ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                {
                    sb.Append(c); lastDash = false;
                }
                else if (c == ' ' || char.IsWhiteSpace(c))
                {
                    if (!lastDash && sb.Length > 0) { sb.Append('-'); lastDash = true; }
                }
                // 中文等 Unicode 字符：保留，IE 支持 UTF-8 id（文档声明 charset=utf-8）
                else if ((int)c > 0x7f)
                {
                    sb.Append(c); lastDash = false;
                }
            }
            return sb.ToString().Trim('-');
        }

        // ---------- 通用转义 ----------

        /// <summary>属性转义：&amp; &quot; &lt; &gt; 都要处理。</summary>
        private static string Attr(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("\"", "&quot;")
                    .Replace("<", "&lt;").Replace(">", "&gt;");
        }

        /// <summary>正文转义（代码块等纯文本）。</summary>
        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        /// <summary>已确认的白名单标签文本：只转义裸文本段，不碰 <...> 标签。</summary>
        private static string EscapeTextPreservingTags(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 32);
            int i = 0;
            while (i < s.Length)
            {
                int lt = s.IndexOf('<', i);
                if (lt < 0)
                {
                    sb.Append(Escape(s.Substring(i)));
                    break;
                }
                sb.Append(Escape(s.Substring(i, lt - i)));
                int gt = s.IndexOf('>', lt + 1);
                if (gt < 0) { sb.Append(Escape("<")); i = lt + 1; continue; }
                sb.Append(s, lt, gt - lt + 1);   // 标签原样（已经过白名单重建）
                i = gt + 1;
            }
            return sb.ToString();
        }

        private static string HtmlDecode(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            // 避免引入 System.Web 依赖，只解最常见的几个实体
            return s.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
                    .Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&nbsp;", " ");
        }

        /// <summary>通用的成对标记替换（不依赖 Regex，避免 ReDoS 与额外 using）。</summary>
        private static string ReplacePairs(string s, string mark, string open, string close)
        {
            if (string.IsNullOrEmpty(s) || mark.Length == 0) return s;
            var sb = new StringBuilder(s.Length + 32);
            int i = 0;
            while (i < s.Length)
            {
                int a = s.IndexOf(mark, i, StringComparison.Ordinal);
                if (a < 0) { sb.Append(s.Substring(i)); break; }
                int b = s.IndexOf(mark, a + mark.Length, StringComparison.Ordinal);
                if (b < 0) { sb.Append(s.Substring(i)); break; }
                sb.Append(s.Substring(i, a - i));
                sb.Append(open).Append(s.Substring(a + mark.Length, b - a - mark.Length)).Append(close);
                i = b + mark.Length;
            }
            return sb.ToString();
        }

        /// <summary>[text](url) / ![alt](url) 解析：支持 url 中含转义右括号的基础情况。</summary>
        private static string ReplaceBracket(string s, string prefix, Func<string, string, string> make)
        {
            var sb = new StringBuilder(s.Length + 64);
            int i = 0;
            while (i < s.Length)
            {
                int a = s.IndexOf(prefix, i, StringComparison.Ordinal);
                if (a < 0) { sb.Append(s.Substring(i)); break; }
                sb.Append(s.Substring(i, a - i));
                int mid = s.IndexOf("](", a + prefix.Length, StringComparison.Ordinal);
                if (mid < 0) { sb.Append(prefix); i = a + prefix.Length; continue; }
                int close = s.IndexOf(')', mid + 2);
                if (close < 0) { sb.Append(prefix); i = a + prefix.Length; continue; }
                string label = s.Substring(a + prefix.Length, mid - a - prefix.Length);
                string url = s.Substring(mid + 2, close - mid - 2);
                sb.Append(make(label, url));
                i = close + 1;
            }
            return sb.ToString();
        }

        /// <summary>`code` 占位抽取：与 ReplacePairs 同构，但回调只拿内容。</summary>
        private static string RegexLikeReplace(string s, string mark, Func<string, string> make)
        {
            var sb = new StringBuilder(s.Length + 32);
            int i = 0;
            while (i < s.Length)
            {
                int a = s.IndexOf(mark, i, StringComparison.Ordinal);
                if (a < 0) { sb.Append(s.Substring(i)); break; }
                int b = s.IndexOf(mark, a + mark.Length, StringComparison.Ordinal);
                if (b < 0) { sb.Append(s.Substring(i)); break; }
                sb.Append(s.Substring(i, a - i));
                sb.Append(make(s.Substring(a + mark.Length, b - a - mark.Length)));
                i = b + mark.Length;
            }
            return sb.ToString();
        }

        /// <summary>取纯文本（去 Markdown 标记），用于生成标题 id。</summary>
        private static string StripInline(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                if (c != '*' && c != '_' && c != '`' && c != '~') sb.Append(c);
            return sb.ToString();
        }

        // ====================================================================
        //  完整 HTML 文档（内联 CSS，深色主题，IE 兼容写法）
        // ====================================================================

        private const string Css = @"
* {box-sizing:border-box}
/* IE 的滚动条实际挂在 html 根元素上：html+body 都隐藏，但 overflow-y:auto 保留滚轮滚动 */
html,body{scrollbar-width:none;-ms-overflow-style:none;overflow-y:auto}
::-webkit-scrollbar{display:none;width:0;height:0}
body{margin:0;padding:18px 20px 28px;background:#15181D;color:#D8DEE9;
     font-family:'Segoe UI','Microsoft YaHei UI','Microsoft YaHei',Arial,sans-serif;
     /* 2026-12-14 用户反馈「字体太小」：正文 14px → 16px，行高 1.7 保持 */
     font-size:16px;line-height:1.7;
     /* 隐藏 IE/Edge 原生滚动条但保留滚轮滚动能力（overflow-y:auto） */
     scrollbar-width:none;-ms-overflow-style:none;overflow-y:auto}
::-webkit-scrollbar{display:none;width:0;height:0}
h1,h2,h3,h4,h5,h6{color:#F2F5F9;font-weight:600;margin:22px 0 12px;line-height:1.4}
/* 标题按比例调大（当前已是 26/21/17，保持并微调，不再缩小） */
h1{font-size:28px;border-bottom:1px solid #2C313B;padding-bottom:10px}
h2{font-size:22px;border-bottom:1px solid #2C313B;padding-bottom:8px}
h3{font-size:18px}
p{margin:12px 0}
a{color:#6FB3FF;text-decoration:none}
a:hover{text-decoration:underline}
img{max-width:100%;height:auto;vertical-align:middle}
p[align=center] img,div[align=center] img{background:#FFFFFF;border-radius:4px;padding:2px 4px}
hr{border:0;border-top:1px solid #2C313B;margin:20px 0}
code{font-family:Consolas,'Courier New',monospace;background:#222833;color:#E6C07B;
     padding:2px 6px;border-radius:4px;font-size:14px}
pre{background:#0F1216;color:#D8DEE9;border:1px solid #2C313B;border-radius:8px;
    padding:14px 16px;margin:14px 0;overflow-x:auto;scrollbar-width:none;-ms-overflow-style:none}
pre code{background:transparent;color:#D8DEE9;padding:0;font-size:14px;line-height:1.7}
table{border-collapse:collapse;margin:14px 0;max-width:100%;font-size:15px}
th,td{border:1px solid #3A404C;padding:9px 13px;vertical-align:top}
th{background:#1E232B;color:#F2F5F9;font-weight:600;text-align:left}
tr:nth-child(even) td{background:#181C22}
blockquote{margin:14px 0;padding:10px 16px;border-left:4px solid #4A6FA5;
           background:#1B2028;color:#C6D0DC}
blockquote p{margin:4px 0}
.github-alert{border-left-width:4px}
.alert-tip{border-left-color:#2EA043;background:#15261A}
.alert-warning,.alert-caution{border-left-color:#D29922;background:#2A2315}
.alert-important{border-left-color:#8957E5;background:#231A30}
.alert-note{border-left-color:#58A6FF;background:#152538}
.alert-title{font-weight:700;color:#F2F5F9;margin:0 0 4px}
ul,ol{margin:10px 0;padding-left:26px}
li{margin:4px 0}
sub{font-size:0.8em;color:#A9B4C2}
strong,b{color:#F2F5F9}
del{color:#8B949E}
";

        private static string BuildDocument(string body)
        {
            var sb = new StringBuilder(body.Length + 1500);
            sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\" />");
            sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\" />");
            sb.Append("<title>README</title><style type=\"text/css\">").Append(Css).Append("</style></head><body>");
            sb.Append(body);
            sb.Append("</body></html>");
            return sb.ToString();
        }
    }
}
