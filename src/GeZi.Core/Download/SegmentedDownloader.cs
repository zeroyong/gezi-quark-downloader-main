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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.GitHub;
using GeZi.Core.Support;

namespace GeZi.Core.Download
{
    /// <summary>分片数据的落盘方式。</summary>
    public enum WriteMode
    {
        /// <summary>
        /// 多个 worker 直接写目标文件的各自区间（峰值 1×，无合并阶段）。
        /// 代价：文件中间存在空洞，未下完时不是有效媒体文件，不可播放。
        /// </summary>
        SharedFile,

        /// <summary>
        /// 每个分片写独立文件，再由合并线程按序 append 到目标文件并删除分片。
        /// 目标文件从偏移 0 起连续增长，因此可「边下边播」；峰值 1×+单片。
        /// 速度与 SharedFile 相当（瓶颈在 CDN 限速，不在写入方式）。
        /// </summary>
        SegmentedFiles,
    }

    /// <summary>
    /// 多连接分片 HTTP 下载器（零外部依赖）。
    /// 与 Python 版的关键区别：不写分片临时文件、不做合并，而是用多个 FileStream
    /// 指向同一个目标文件、各自 seek 到自己的区间顺序写（底层同样是 pread/pwrite），
    /// 因此磁盘峰值占用恒为 1×，且没有合并阶段。续传用 sidecar 文本文件记录各分片已写字节。
    /// </summary>
    public class SegmentedDownloader : IDisposable
    {
        private readonly int _threads;
        private readonly string _ua;
        private readonly string _referer;
        private readonly string _cookie;
        private readonly WriteMode _writeMode;
        private readonly CookieContainer _jar;
        private readonly HttpClient _http;

        /// <summary>
        /// 本次下载的身份上下文（2026-11-02 新增，网盘抽象 P0）。
        ///
        /// <para>以前身份散在 <c>_ua</c> / <c>_referer</c> / <c>_cookie</c> 三个字段 +
        /// <c>BuildHeaders()</c> 里硬编码的 <c>QuarkConstants.Origin</c> + <c>SeedCookies()</c>
        /// 里写死的 <c>.quark.cn</c> 域 —— 结果 UC 的下载带着夸克身份，必被 OSS 403。
        /// 现在全部收到这个字段里，下载器不再认识任何具体网盘。</para>
        /// </summary>
        private readonly DownloadContext _ctx;

        /// <summary>
        /// 分片/续传元数据的**根目录**覆盖（null = 与目标文件同级，即默认行为）。
        ///
        /// 支持它的理由（对齐 Python Flet 版的 part_dir）：把分片集中放到另一个盘
        /// （例如把小分片放 SSD、大文件放机械盘），或避免分片污染下载目录。
        /// 留空即保持原有"同级 .qparts"行为，零风险。
        /// </summary>
        private readonly string _partsRoot;

        /// <summary>
        /// 新建分片目录时是否设为「隐藏」（对齐 Python Flet 版的 hide_parts）。
        /// 静态属性，由 UI 层在加载设置后设置一次；只影响外观，不影响功能。
        /// 默认 true，与 Python 版默认一致。
        /// </summary>
        public static bool HidePartsDir { get; set; } = true;

        /// <summary>
        /// 诊断日志出口。UI 层可挂上去看"到底切了几片、用了几个连接"，
        /// 否则线程数设置是否生效对用户完全是黑箱。
        /// </summary>
        public Action<string> Log { get; set; }

        /// <summary>
        /// 诊断快照出口（可选）。每 5 秒回调一次，喂给 UI 的**结构化诊断面板**。
        ///
        /// <para>
        /// 与 <see cref="Log"/> 的分工：<see cref="Log"/> 是给人读的文本行（也写进日志框），
        /// 这里是给程序读的结构化数据 —— 面板可以直接把数值填进表格/进度条，
        /// 不必去正则解析日志字符串。**两者同源同频**，不会出现"日志说 254、面板说 200"的分歧。
        /// </para>
        /// </summary>
        public Action<DiagnosticsSnapshot> Diagnostics { get; set; }

        /// <summary>
        /// 直链刷新回调。夸克直链带时效签名，长任务下载到一半签名过期是常态；
        /// 没有这个回调时只能整个任务失败，用户得重新解析分享、从头再下。
        /// 挂上之后：遇到 401/403/412 会自动重新取一条直链，
        /// 用新链接着下 —— 已下载的部分（.qmeta 与分片）原样保留，不重下。
        /// 由 UI 层提供，因为它才知道这个文件对应的 fid / token / 分享上下文。
        /// </summary>
        public Func<CancellationToken, Task<string>> LinkRefresher { get; set; }

        // ==================== 【2026-12-14】GitHub 通道轮换（借鉴 YunX fallbackUrl） ====================
        //
        // 【背景】用户实测 GitHub 221MB 下载卡在最后 0.04MB（99.9%），根因是 gh-proxy 镜像
        // 单通道被 CDN 限到 ~1.5MB/s 并挂住收尾。YunX 的做法是给 GitHub 任务配
        // 「镜像 ↔ 原始直链」双通道，收尾停滞时轮换；GeZi 原有 LinkRefresher 只对网盘
        // 任务挂了回调，GitHub 任务为 null → 主循环 :1601 直接 break，换通道这条路不存在。
        //
        // 【方案】在下载器内部按 URL 特征识别 GitHub 任务，内置镜像↔原始直链轮换：
        // 不需要 UI 传回调，重试/续传任务自动生效；只换 URL，绝不动分片与 .qmeta。

        /// <summary>本次任务是否已轮换过通道（同一通道反复横跳没有意义）。</summary>
        private bool _githubChannelRotated;

        /// <summary>URL 是不是 GitHub 下载通道（gh-proxy 镜像 或 原始 GitHub 直链）。</summary>
        private static bool IsGitHubChannel(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            return url.IndexOf("github.com", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("gh-proxy", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("githubusercontent.com", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 轮换到另一条 GitHub 通道：镜像 ↔ 原始直链。
        /// <para>镜像 URL = prefix + 原始直链（GitHubUrlBuilder.MirrorUrl），
        /// 所以剥掉前缀即是原始直链；当前已是原始直链则改走默认镜像。</para>
        /// 返回 null = 不是 GitHub 任务或已轮换过（调用方按原链接处理）。
        /// </summary>
        private string RotateGitHubChannel(string currentUrl)
        {
            if (!IsGitHubChannel(currentUrl) || _githubChannelRotated) return null;
            string next = null;
            string prefix = GitHubUrlBuilder.DefaultMirrorPrefix;
            if (currentUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                next = currentUrl.Substring(prefix.Length);   // 镜像 → 原始直链
            }
            else if (currentUrl.IndexOf("github", StringComparison.OrdinalIgnoreCase) >= 0
                     || currentUrl.IndexOf("gh-proxy", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // 原始直链 → 镜像（用默认前缀；用户自定义前缀的镜像也能被上面的 StartsWith 剥回原始）
                next = GitHubUrlBuilder.MirrorUrl(currentUrl);
            }
            if (string.IsNullOrEmpty(next) || string.Equals(next, currentUrl, StringComparison.Ordinal))
                return null;
            _githubChannelRotated = true;
            Log?.Invoke("[GitHub通道] 收尾/校验未通过，已从 " + (currentUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? "镜像" : "原始直链")
                + " 轮换到 " + (next.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? "镜像" : "原始直链")
                + "（已下载分片与进度全部保留）。");
            return next;
        }

        /// <summary>
        /// 【免转存专用】为 true 时，失败文案**不再承诺"可续传"**。
        ///
        /// 【为什么】免转存的续传取链依赖分享的 <c>stoken</c>，而本程序**续传时不会重新换 stoken**
        /// （全代码只在解析分享那一刻取一次）→ stoken 一过期就**永远取不到新链**。
        /// 此时提示还写着"重试可续传"，用户只会反复重试、反复失败。
        /// 由 UI 层按任务的 <c>Pending.FromShare</c> 设置（FromShare == true ⟺ 免转存）。
        /// </summary>
        public bool ResumeCannotRefresh { get; set; }

        /// <summary>
        /// 本次下载的「流式读取视图」（仅 SegmentedFiles 模式创建）。
        /// 边下边播服务用它按任意偏移读取：已合并前缀读目标文件，
        /// 尚未合并的分片直接读分片文件 —— 这样才能播到"后面的部分"。
        /// </summary>
        public StreamMap CurrentStreamMap { get { return _streamMap; } }
        private volatile StreamMap _streamMap;

        /// <summary>优先下载 [start,end] 覆盖的分片（由边下边播的 Range 请求驱动）。</summary>
        private volatile Func<long, long, int> _boostImpl;

        /// <summary>
        /// 把某个字节区间涉及的分片提到队首。返回是否真的排入了新分片。
        /// 播放器 seek / 读 MP4 尾部索引时调用，避免"按顺序下"只能干等。
        /// </summary>
        public bool BoostRange(long start, long end)
        {
            var f = _boostImpl;
            if (f == null) return false;
            try { return f(start, end) > 0; }
            catch { return false; }
        }

        /// <summary>
        /// 单次任务内允许重新取链的次数上限。
        ///
        /// 必须有上限：若服务端一直回 403（例如文件被风控、分享已被关闭），
        /// 无上限就会变成"取链→失败→再取链"的死循环。
        ///
        /// 定 5 的依据：9GB 文件按实测 ~9MB/s 要跑 17 分钟，
        /// 若直链 TTL 是 5~10 分钟，一次任务可能碰上 2~4 次过期，3 次会偏紧；
        /// 而 5 次即使全部白跑（每次约 0.3 秒接口调用 + 一次冷启动错峰），
        /// 额外开销也在可接受范围内。真到上限了也不会丢进度，用户可手动重试续传。
        /// </summary>
        private const int MaxLinkRefreshes = 5;

        /// <summary>
        /// 上一次运行结束时还剩多少分片没下完（0 = 未知）。
        ///
        /// <para>【2026-10-24 新增】用于判定"这次失败是不是发生在收尾阶段"。
        /// 收尾阶段（只剩 ≤4 片）的停滞几乎都是 CDN 把这几片调度到了慢节点，
        /// 正确的处理不是傻等或反复重试同一链接，而是**换一条直链**换节点。
        /// 见主循环里 tailStall 那段注释。</para>
        /// </summary>
        private int _lastRemainParts;

        /// <summary>
        /// 停滞中止时记录的**剩余字节量**（2026-11-15 新增）。
        /// <para>【为什么光数片不够】tailLimit 上限是 32 片，而用户实测收尾时
        /// 剩 57 片（每片只剩几十 KB）—— 按片数判「不是收尾」→ 停滞中止后
        /// **不换链**直接失败。改成片数与字节量双判据：剩余 ≤16MB 也算收尾。</para>
        /// </summary>
        private long _lastRemainBytes;

        /// <summary>
        /// 【2026-12-10 新增·UC 大文件尾部断崖】worker 因"慢读且本片剩余仍很大"主动收兵后置位，
        /// 要求外层主循环**必须换链**（换 CDN 节点）再续传。
        /// <para>用户实测：UC 340.76MB/256 线程，剩 40MB 时 30/256 连接、13 B/s，掐断 3 次后
        /// 旧逻辑"认了这条慢连接继续读"= 磨 35 天；而手动重试（换链换节点）立刻回到 1.56MB/s。
        /// 对照 gopeed：readTimeout 15s + 64 次重试、从 Begin+Downloaded 续传、不丢字节；它靠重试同一条链
        /// 换节点，而 GeZi 的慢读重试被限成 3 次，故大剩余量时应升级为任务级失败让外层换链。</para>
        /// <para>防死循环：不另造计数器 —— 外层换链照常走 refreshed++ / maxRefreshes
        /// （ComputeMaxLinkRefreshes）配额，达上限自然 break。换链开始后清零本标志。</para>
        /// </summary>
        private volatile bool _forceLinkRefresh;

        /// <summary>
        /// 上一次运行时的实际并发路数（0 = 未知）。
        ///
        /// <para>【2026-10-24 新增】主循环判断"收尾阶段"要用它算收尾上限
        /// （见 <see cref="PreemptEndgameDivisor"/>）：收尾上限是**相对并发**的，
        /// 只剩 6 片在 238 路下已是极尾，但在 8 路下还不算。
        /// 主循环拿不到 AttemptAsync 内部的 workerCount，故用字段桥接。</para>
        /// </summary>
        private int _lastWorkerCount;

        /// <summary>
        /// 【2026-10-25 新增】后台预取任务换出来的**最新直链**。
        ///
        /// <para>用途：当 worker 仍然撞上 403（预取没赶上、或新链也立刻被限）时，
        /// 外层主循环要换链 —— 如果这时再用自己手里的旧 `url` 去对比/重试，
        /// 就会白白多取一次链（预取刚取过的还热着）。有了这个字段，
        /// 外层可以优先采用它，省掉一次接口调用。</para>
        /// <para>由 <c>RunSegmentedAsync</c> 在预取成功时写入；外层读后即可清空。</para>
        /// </summary>
        private volatile string _prefetchedUrl;

        /// <summary>动态刷新上限的**封顶值**（见 <see cref="ComputeMaxLinkRefreshes"/>）。</summary>
        private const int MaxLinkRefreshesCap = 60;

        /// <summary>
        /// 换链配额估算用的保守 TTL（秒），仅被 <see cref="ComputeMaxLinkRefreshes"/> 使用。
        /// 【2026-12-10】注意：这**不是**直链真实寿命——实测夸克 Expires 是小时级，
        /// 这里 300 秒只是" pessimistic 估算下多久该允许换几次链"的配额基准，
        /// 不再用于触发预取换链（预取已整体停用，见 RunSegmentedAsync 里的说明）。
        /// </summary>
        private const int LinkTtlSeconds = 300;

        /// <summary>
        /// 【2026-10-25 新增】提前换链的时机：用到 TTL 的这个比例就去预取新链。
        ///
        /// <para>取 0.5（= 150 秒）而不是 0.9：夸克直链的**实际**存活时间波动很大
        /// （实测 5~10 分钟，也可能更短），留一半余量才来得及。
        /// 预取是"提前备好"而不是"过期补救"，所以宁可早一点。</para>
        /// <para>【2026-12-10 已停用】按时间预取换链整体删除（掉速元凶，见 RunSegmentedAsync 注释），
        /// 本常量保留仅为历史记录，当前无引用。</para>
        /// </summary>
        private const double PrefetchAtTtlRatio = 0.5;

        /// <summary>
        /// 【2026-10-25 新增】两次预取之间的最短间隔（秒），防止接口被刷爆。
        /// 【2026-12-10 已停用】随预取 task 一起停用，当前无引用。
        /// </summary>
        private const int PrefetchMinIntervalSec = 60;

        /// <summary>
        /// 【2026-10-25 新增】预取轮询周期（秒）。只是"看看该不该换"，不换就白跑一次判断。
        /// 【2026-12-10 已停用】随预取 task 一起停用，当前无引用。
        /// </summary>
        private const int PrefetchTickSec = 5;

        /// <summary>
        /// 【2026-10-25 新增】worker 领不到片时最多等多久（毫秒）才放弃退出。
        ///
        /// <para>【为什么需要"等"而不是立刻退出】见 worker 循环里那段长注释：
        /// 队列空 ≠ 活干完。收尾阶段剩几十片时，先领到片的 worker 在磨，
        /// 队列暂时空；若其余 worker 立刻回家，一旦那些片被抢占/切分放回队列，
        /// **就再没人接**——实测并发会从 256 塌到 62 再到个位数。</para>
        ///
        /// <para>取 60 秒：足够覆盖"某一片慢、被抢占后重新入队"的周期
        /// （抢占冷却最长 10 秒、慢速爬行判定 20 秒），又不至于让真的卡死
        /// 的任务无限期挂着 —— 超时后仍由停滞看门狗给结论并换链。</para>
        /// </summary>
        private const int WorkerIdleGiveUpMs = 60_000;

        /// <summary>
        /// 【2026-10-25 新增】可热切换的直链持有盒。
        ///
        /// <para>【要解决什么】用户实测：669MB 的文件下到 665MB（99.3%）时
        /// 连接数从 240 骤降到 4、速度 0 B/s，最终测出直链返回 **403** ——
        /// 签名已过期。而原来的自愈只在"所有 worker 都因 403 退出之后"
        /// 才由外层换链，中间白白卡了几分钟；更糟的是此时若只剩少数分片，
        /// worker 已经全部 `return`，没有人再去领片，形成"看着在下载、其实死了"。</para>
        ///
        /// <para>【为什么用盒子】worker 是闭包捕获参数的，`string url` 一旦捕获
        /// 就没法从外面改。改成读这个盒子后，预取任务可以在**不中断任何连接**的
        /// 前提下把新链放进来，下一次建连自然就用新链 —— 真正做到"热切换"。</para>
        /// </summary>
        private sealed class LinkBox
        {
            /// <summary>当前可用的直链（volatile：由预取任务写、多个 worker 并发读）。</summary>
            public volatile string Url;
            /// <summary>这条链是什么时候拿到的（UTC ticks，用 Interlocked 读写）。</summary>
            public long IssuedTicks;
            /// <summary>已换过几次（区分"同一时刻多条 worker 同时发现过期"）。</summary>
            public int Version;
        }

        /// <summary>
        /// 最近一次探测到的文件总大小（字节，0 = 还没探到）。
        /// <para>用于按文件大小动态决定"允许刷新几次直链"：大文件要下很久，
        /// 固定 5 次会在中途耗尽 → 卡在 99% 再也刷不到新链。</para>
        /// </summary>
        private long _lastProbedTotal;

        /// <summary>
        /// 按文件大小动态算出"最多允许刷新几次直链"。
        ///
        /// <para>【为什么需要】原来写死 <see cref="MaxLinkRefreshes"/> = 5。
        /// 一个 30GB 文件按 2MB/s 要下 4 小时，而直链 TTL 只有 5~10 分钟 →
        /// 需要刷新 24 次以上，5 次远远不够，表现就是"下到 99% 卡住不动"。</para>
        ///
        /// <para>【算法】用**悲观速度 2MB/s** 估算总耗时，除以 TTL 得到需要的次数，再 +1 兜底。
        /// 夹到 [<see cref="MaxLinkRefreshes"/>, <see cref="MaxLinkRefreshesCap"/>] ——
        /// 下限保证小文件行为不变，上限防止接口被刷爆。</para>
        /// </summary>
        private static int ComputeMaxLinkRefreshes(long totalBytes)
        {
            if (totalBytes <= 0) return MaxLinkRefreshes;

            const double pessimisticBytesPerSec = 2.0 * 1024 * 1024;   // 2MB/s 悲观估计
            double estSeconds = totalBytes / pessimisticBytesPerSec;
            double need = Math.Ceiling(estSeconds / LinkTtlSeconds) + 1;

            if (need < MaxLinkRefreshes) return MaxLinkRefreshes;
            if (need > MaxLinkRefreshesCap) return MaxLinkRefreshesCap;
            return (int)need;
        }

        /// <summary>
        /// 合并线程收到收尾信号后，还要连续多少轮读不到新数据才真的退出。
        /// 每轮约 100ms，10 轮 ≈ 1 秒宽限 —— 用来覆盖"worker 最后一段还在它自己的
        /// 文件缓冲里、尚未落到盘上"这个窗口。详见合并循环里收尾分支的注释。
        /// </summary>
        private const int MergeStallRounds = 10;

        /// <summary>单个分片的最大重试次数（首次尝试之外）。</summary>
        private const int MaxSegmentRetries = 4;

        /// <summary>
        /// **单片**最多因"慢读"掐断重连的次数（2026-11-15 新增，对齐 YunX 的 PREEMPT_MAX=3）。
        /// <para>【为什么必须限次】CDN 全局慢时（用户实测 4KB/10 秒 ≈ 400 B/s），
        /// 重连换节点换不到好的 —— 无限掐断 = 把 MaxSegmentRetries 全耗在
        /// "重连→还是慢"上，片永远下不完、worker 重试耗尽后退出。
        /// 限次后：掐 3 次认命，用当前慢连接把片读完 —— 慢，但一定读得完。</para>
        /// </summary>
        private const int SlowReconnectMaxPerPart = 3;

        /// <summary>
        /// 剩余量低于此值就不再因慢读掐断重连（2026-12-14 从 128KB 降到 32KB，
        /// 对齐 Gopeed tailMinRangeSize=16KB×2）：收尾期剩几十 KB 但很慢的片，
        /// 原 128KB 门槛把它挡在重连之外，既不被互助也不被重连，只能磨到完。
        /// 32KB 仍覆盖"重连握手成本 > 慢读完剩余"的边界，再低就不划算。
        /// </summary>
        private const long SlowReconnectMinRemainBytes = 32 * 1024;

        /// <summary>
        /// 真实并发天花板。用户选的档位可以很高，但物理上"同时开着的连接数"
        /// 必须有个上限，否则会把本机网络栈和家用路由器的 NAT 表一起打爆。
        ///
        /// 为什么定在 512：
        /// - 512 路需要路由器 NAT 会话表有足够余量（企业级设备轻松，
        ///   中高端家用路由也通常能扛，但老旧的百元路由可能吃力）。
        /// - 512 路 × 256KB 读缓冲 ≈ 128MB，加上文件缓冲仍在可控范围。
        /// - 这是"还能正常工作"的经验上限；再往上（1024+）收益趋近于零，
        ///   而风险（连接超时风暴、整网卡死）急剧上升，故不再放宽。
        ///
        /// 注意：这个值不是"越大越快"。多数家宽在 64~128 路就已跑满，
        /// 继续加只是让首字节更慢、更容易触发服务端限流。
        /// 超过此值时不再真的开那么多连接，而是靠"分片多于连接数"让快的先领活
        /// （工作窃取）——并发度不降，但资源占用被钉住。
        ///
        /// 【单一事实来源】UI 档位、设置夹取、线程池预热都引用这一个值，
        /// 不要再在别处写死 512，否则改一处漏一处就会出不一致的 bug。
        /// </summary>
        // 实测（2026-10-02，真实直链，4 轮）：1024 档仅比 512 快约 5%（23.20 vs 22.33 MB/s），
        // 而单连接速**减半**（44.7 → 23.2 KB/s，配额被摊薄，已近天花板），
        // 且 1024 档出现 `AggregateException` / 任务未结束的异常率更高。
        // 收益不显著、连接数翻倍（路由器 NAT 压力 + 风控风险），故**维持 512**。
        /// <summary>
        /// 是否输出**逐任务**的 5 秒诊断日志（默认 **false**）。
        ///
        /// 【为什么默认关】多任务并发时它是日志刷屏的元凶：11 个任务 × 每 5 秒一行
        /// = 每分钟 130+ 行「运行中: …/s，活跃连接 …，命中 IP …」，把"开始下载 /
        /// 下载完成 / 失败重试"这些用户真正关心的行全冲掉了。
        /// 要排查"速度上不去卡在哪"时把它设成 true 即可；
        /// 诊断面板（结构化快照）**不受这个开关影响**。
        /// </summary>
        public static bool PerTaskDiagLog = false;

        /// <summary>
        /// 当前同时下几个任务（由 UI 在开批次时告知，仅用于诊断日志的推算）。
        /// 0 = 未知。不参与任何调度决策，只影响日志里那句"N 个任务 × M 路"的算术。
        /// </summary>
        public static int ParallelTasksHint
        {
            get { return _parallelTasksHint; }
            set { _parallelTasksHint = value; }
        }
        private static int _parallelTasksHint = 0;

        // 并发诊断的三类结论各自只报一次（避免每 200ms 刷屏）
        private bool diagSlowConnLogged;
        private bool diagFewConnLogged;
        private bool diagTailLogged;

        public const int MaxRealConcurrency = 512;

        // ==================== 慢连接抢占（preempt）====================
        //
        // 移植自云析 YunX 的 Agent.md §5.3.1，详见
        // docs/并发调度-云析与N_m3u8DL对标.md。
        //
        // 治的是什么病：网盘 CDN 是**按连接**限速的，个别连接会落在慢节点上。
        // 云析的真机日志（70.6MB 文件）：
        //   在飞=1 used=1/64 剩主池片=0 总速=3.2 KB/s 剩余=25.0KB
        //     └ m169 块大小=256.3KB 已收=231.3KB 瞬时=3.2 KB/s 已跑=42s
        // 即**最后 500KB 拖了 37 秒**，其余 61 路早已空转；多数连接 40~80KB/s，
        // 慢的只有 3~7KB/s —— 不是整站变慢，是那几条连接坏了。
        //
        // 这与「片数 ≫ 并发」是**互补**的两种手段，别互相替代：
        //   片数 ≫ 并发 → 让快连接一直有活干（缓解尾部塌缩）
        //   慢连接抢占 → 让慢连接不把任务拖到死（根治收尾长尾）
        //
        // 核心保证（照搬云析，改动时必须守住）：
        //   抢占**只掐当前这一片的连接**，已写字节全部保留在 part.W，
        //   分片重新入队，下一轮从断点续传 —— **不退避、不计失败**。
        //   因此抢占永不丢数据、不产生空洞。

        /// <summary>绝对下限：瞬时速度低于此值才算"慢"（正常连接 40~80 KB/s）。</summary>
        private const long PreemptMinBps = 12 * 1024;

        /// <summary>看门狗采样周期（秒）。</summary>
        private const double PreemptTickSec = 5.0;

        /// <summary>至少跑这么久才判定，避开建连与 TCP 慢启动阶段。</summary>
        private const long PreemptMinAgeMs = 15_000;

        /// <summary>同一分片两次抢占之间的冷却，防重连风暴。</summary>
        private const long PreemptCooldownMs = 10_000;

        /// <summary>剩余太少就不折腾了。</summary>
        private const long PreemptMinRemain = 128 * 1024;

        /// <summary>
        /// 动态窃取时，被切分片必须至少这么大（切完两半各 ≥ 此值）。
        /// 太小就别切了 —— 切碎的握手开销超过收益。
        /// 【2026-10-24 从原版补回】原值 512KB，与之一致。
        /// </summary>
        private const long MinStealBytes = 512 * 1024;

        /// <summary>单个分片最多被抢 3 次（全站都慢时防止无限重连）。</summary>
        private const int PreemptMax = 3;
        /// <summary>
        /// 【2026-10-06 新增】收尾阶段（在飞 ≤ <see cref="PreemptEndgameInflight"/>）的单分片抢占上限。
        ///
        /// 🚨 为什么收尾期要放宽：用户实测日志 ——
        ///   「慢连接抢占: 本轮掐掉 1 路（阈值 12.0 KB/s，在飞 2 路，收尾阶段）」
        ///   隔 10 秒又一条，然后**再也没有了** —— 因为每片 3 次机会在 30 秒内就烧完了，
        ///   剩下的两片只能干等 → 速度掉到 0 → 45 秒后被看门狗判"网络阻断"中止。
        ///
        /// 收尾期的成本极低（只剩几路在跑，多抢几次不会造成重连风暴），
        /// 而收益是"任务能下完" —— 所以这里给足机会（30 次 × 3 秒冷却 ≈ 90 秒）。
        /// ⚠️ 非收尾阶段仍然用 3 —— 那里并发高，抢太多次会变成"每轮空掐几路"。
        /// </summary>
        private const int PreemptMaxEndgame = 30;
        /// <summary>
        /// 【2026-10-06 新增】收尾阶段的抢占冷却（比常规的 10 秒短）。
        /// 只剩几路时，干等的代价远大于重连，所以冷却也一起缩短。
        /// </summary>
        private const long PreemptEndgameCooldownMs = 3_000;

        /// <summary>每轮最多抢 2 路，避免同时掐掉一大片连接。</summary>
        private const int PreemptPerTick = 2;

        /// <summary>
        /// 在飞路数 ≤ 此值视为"收尾阶段"，放宽年龄与剩余门槛。
        /// 这是云析设计的精髓：只剩几路在磨时，那几路的速度就是用户看到的
        /// 总速度，此时重连握手（~0.5s）远比继续等便宜。
        /// </summary>
        private const int PreemptEndgameInflight = 3;

        /// <summary>
        /// 【2026-10-24 新增】收尾判定之二：在飞路数相对总并发"很少"时也算收尾。
        ///
        /// <para>🚨 用户实测（248MB 视频，102 路并发，卡在最后 97KB）：</para>
        /// <code>
        ///   auddk_77 @KBJSVIP.mp4   1/102 连接   0 B/s   99.9% 剩 50 秒
        /// </code>
        /// <para>只剩 1 路在飞，虽然满足 ≤3 的绝对判据，但**换链后 _lastRemainParts 立刻清零**，
        /// 且 412 过期时 worker 各自 break 退出、无人再领片 —— 两者叠加就是死循环。</para>
        ///
        /// <para>判据取"在飞 ≤ max(3, 并发/8)，且不超过 32"：既要真的很少（相对总量），
        /// 又要避免低并发用户被误判（32 路时阈值 4，仍很严）。</para>
        /// </summary>
        private const int PreemptEndgameDivisor = 8;
        private const int PreemptEndgameInflightMax = 32;

        /// <summary>
        /// 【2026-10-24 新增】"慢速爬行"阈值（字节/秒）。
        ///
        /// <para>低于此值且落在收尾阶段时，认为这几片被 CDN 调度到了坏节点。
        /// 取 16KB/s 的依据：健康单连接实测 40~80KB/s，
        /// 用户实测坏节点是 12.97KB/s 与 94 B/s —— 都远低于此线。</para>
        /// <para>⚠️ 不能设太高：正常收尾时剩 1~2 片、每路 30KB/s 是健康的，
        /// 若定到 64KB/s 会把正常收尾判成故障，反复换链反而更慢。</para>
        /// </summary>
        private const double CrawlBps = 16 * 1024;

        /// <summary>
        /// 单个 HTTP 请求的总超时（秒）。
        ///
        /// <para>【2026-11-09 新增·对齐 YunX】原来 HttpClient 是
        /// <c>Timeout.InfiniteTimeSpan</c>（完全禁超时），导致被 CDN 挂住的连接
        /// 在 ReadAsync 上永久阻塞 —— 而 .NET Framework 的内容流读取不响应
        /// CancellationToken，抢占也掐不断，只能等 TCP 自己超时（数分钟）。
        /// 这就是"尾部 3/81 连接、0 B/s 卡死"最直接的原因。</para>
        ///
        /// <para>YunX 的下载客户端设的是 readTimeout=60s，被挂的连接 60 秒后
        /// 抛异常 → 重试/抢占 → 尾部只是慢一下。这里取 300 秒是因为 GeZi 的
        /// 单片可能达数 MB（比 YunX 的弹性块大得多），慢速链路上需要更宽裕的余量。
        /// 真正"挂住不给数据"的场景 5 分钟内必然触发。</para>
        /// </summary>
        private const int DownloadRequestTimeoutSec = 300;

        /// <summary>
        /// **单次 ReadAsync** 的超时（秒）。2026-11-10 新增，对齐 Gopeed 的 <c>readTimeout</c>。
        ///
        /// <para>【它和 <see cref="DownloadRequestTimeoutSec"/> 是两回事】
        /// 后者是"一个 HTTP 请求从发出到结束"的总时长；前者是"这一次读多久没数据就放弃"。
        /// 真正治病的是**前者**：CDN 把连接挂住时，总超时（300 秒）在等的过程中
        /// worker 是完全失能的 —— 用户实测 76.5% 就整片停死、22 个 worker 只有 5 个活跃。</para>
        ///
        /// <para>【取值】Gopeed 用 15 秒（<c>fetcher.go:38 readTimeout = 15 * time.Second</c>）。
        /// 这里取 20 秒：比 Gopeed 宽松一点（国内到 UC/夸克 CDN 的 RTT 波动更大），
        /// 但仍远小于原来那 300 秒 —— 被挂的连接最多拖 20 秒就会重连换一条。</para>
        ///
        /// <para>⚠️ 不能更短：正常慢速连接（实测最差 ~600B/s）在 8KB 缓冲下
        /// 读完一块需要十几秒，阈值太小会把正常慢速下载误杀成故障。</para>
        /// </summary>
        private const int ReadTimeoutSec = 20;

        // ==================== 慢连接重连（2026-11-10 晚新增）====================

        /// <summary>
        /// 单次读取慢于这个速率（字节/秒）就记一次"慢读"。
        ///
        /// <para>【为什么门槛压到 2KB/s 这么低】这不是"正常速度"的分界线，而是
        /// **"这条连接已经没救了"** 的分界线。实测被限速的连接是 216~319 B/s
        /// （一次读 12~19 秒才回 4KB）；正常连接最差也有几十 KB/s。
        /// 压低是为了**绝不误伤正常慢速下载** —— 错杀会让好连接被反复重连，反而更慢。</para>
        /// </summary>
        /// <summary>
        /// 慢读重连的绝对下限。【2026-11-15 修】2KB/s → **12KB/s**，对齐 YunX 的
        /// PREEMPT_MIN_BPS。依据（YunX DownloadManager.kt 实测注释）：网盘 CDN
        /// **按连接限速**，多数连接 40~80KB/s、慢节点只有 3~7KB/s —— 低于 12KB/s
        /// 的连接必然是慢节点，重连换节点稳赚；原值 2KB/s 会让 3~11KB/s 的慢节点
        /// 长期占着片不撒手，收尾阶段正是它们拖死总速度。
        /// </summary>
        /// <summary>
        /// 判定"连接真的慢"的**平均速率**下限（2026-11-15 二次修正：12KB/s → 2KB/s）。
        ///
        /// <para>【为什么调回 2KB/s】12KB/s 是 YunX 的**抢占**门槛（决定"要不要把活
        /// 分给别的连接"），不是"要不要掐断这条连接"。掐断要付 TLS 握手 + 重新爬窗口
        /// 的代价，判据必须严得多。用户实测：7.2KB/s 的连接被判"过慢"抛异常，
        /// 重试耗尽后整个任务报失败（进度 72.7% 却显示"失败"）——纯属误伤。</para>
        ///
        /// <para>【配合累计窗口】单次 ReadAsync 常只回 4096 字节（TCP 分段），
        /// 拿单次算速率会严重低估；现在用 attempt 的累计平均速率判定，见
        /// <see cref="SlowReadWindowMs"/>。</para>
        /// </summary>
        private const long SlowReadBytesPerSec = 2 * 1024;

        /// <summary>
        /// 慢读判定的最小观察窗口（2026-11-15 新增）：attempt 跑够这么久才开始算平均速率，
        /// 太短的窗口会被建连、TLS 握手、首个 4096 字节等启动开销淹没。
        /// </summary>
        private const long SlowReadWindowMs = 8000;

        /// <summary>
        /// 连续多少次"慢读"就掐断这条连接、重新建连。
        ///
        /// <para>【为什么用"连续 N 次"而不是"单次超时"】用户实测的限速特征很刁钻：
        /// 每次都在超时之前给一点数据（12.8 秒、18.9 秒，都差一点没到 20 秒看门狗），
        /// 所以单次超时**永远抓不到**这种连接。而连续多次都慢是确定性信号：
        /// 这条连接分到的节点就是慢的，只有换连接才有救。</para>
        ///
        /// <para>取 3 次：偶发抖动不会误触发；真被限速时约 40~60 秒内会重连。</para>
        /// </summary>
        private const int SlowReadStrikes = 3;

        /// <summary>收尾阶段的最低年龄门槛。</summary>
        private const long PreemptEndgameMinAgeMs = 3_000;

        // ==================== 【2026-10-31 新增】尾部收缩（移植自 YunX）====================
        //
        // 【要解决什么｜用户实测】任务收尾阶段（99.8% 附近）连接数掉到 0/256、
        // 速度只剩 32 B/s，剩余时间估算暴涨。
        //
        // 【为什么 v2.8.8 那轮修完还是掉速】
        // 那五处修的都是"检测到慢了怎么补救"（412 收兵、tailStall 动态阈值、
        // 慢速爬行检测、收尾判据相对化）。而根因在**分片粒度**：
        //   动态窃取（SplitLongestPartIfNeeded）只会把一片**切成两半** →
        //   剩 500KB / 32 路时，最多只有 2 路在跑，其余 30 路空转。
        //
        // 【YunX 的做法（ElasticAllocator）】
        // 当剩余字节不足以让每条连接分到一整块时，把块压到
        //   block = clamp(remaining / workers, 64KB, base)
        // 即**把剩余字节均分给所有在飞连接**，让全部连接一起冲最后一段。
        // 对比效果（剩 500KB / 32 路）：
        //   切半   → 2 路在跑
        //   收缩   → 32 路各领 ~15KB，全在跑
        //
        // ⚠️ 为什么只加"尾部收缩"而不整套搬 ElasticAllocator：
        //    GeZi 用固定分片区间 + .qmeta 记录每片 W（已写字节）。
        //    若改成"每次运行分片区间都可能不同"，.qmeta 的 W 立刻对不上，
        //    断点续传直接失效。所以这里只做**追加式切分**：
        //    区间只被切细、从不重排，已有的 W 全部保留 → 断点续传天然兼容。
        /// <summary>
        /// 尾部收缩时，切出来的新片最小多少字节。
        /// <para>取 64KB 对齐 YunX 的 MIN_TAIL_BLOCK：再小则 Range 请求与建连开销
        /// 会超过"多一路并行"带来的收益。</para>
        /// </summary>
        private const long TailShrinkMinBytes = 64 * 1024;
        /// <summary>
        /// 尾部收缩的触发阈值：剩余**未完成字节**少于「在飞路数 × 此值」时，
        /// 认为已进入"可以均分给所有连接"的收尾形态。
        /// <para>取 1MB：一片的最小粒度。剩余不足每路 1MB 时，
        /// 继续按整片发牌必然出现"路多片少"的空转。</para>
        /// </summary>
        private const long TailShrinkPerWorkerBytes = 1L * 1024 * 1024;

        /// <summary>
        /// 下载中途"让片"的检查间隔（字节）。每写这么多字节检查一次活跃连接数。
        /// <para>取 512KB：太小则检查过于频繁（Interlocked 读取 + 队列操作有开销），
        /// 太大则反应迟钝 —— 10MB 文件若隔 2MB 才查一次，只剩最后 1MB 时才动作就晚了。</para>
        /// </summary>
        private const long YieldCheckBytes = 512 * 1024;

        /// <summary>
        /// 让片时，本片至少要还剩这么多字节才值得切（否则切出来的片太小，纯属开销）。
        /// <para>【2026-11-09 修】原来是 1MB —— 这是"尾部掉速修不掉"的直接原因。
        /// 用户实测截图：29.33MB 的文件下到 99.3%、**只剩约 200KB**、1/79 连接、8 B/s。
        /// 200KB &lt; 1MB，让片逻辑**一次都不会触发**，那 1 路只能以 8 B/s 磨到底。</para>
        /// <para>改成 64KB，对齐 YunX 的 <c>MIN_TAIL_BLOCK</c>：再小则 Range 请求与
        /// 建连开销会超过"多一路并行"带来的收益。</para>
        /// </summary>
        private const long YieldMinRemainBytes = 64 * 1024;

        /// <summary>
        /// 让片检查的**时间**间隔（毫秒）。
        ///
        /// <para>【2026-11-09 新增·关键】原来这里是按字节触发（每写 512KB 检查一次）。
        /// 那在**慢速收尾**时是死循环般的失效：用户实测 8 B/s 时，
        /// 要写满 512KB 需要约 17 小时 —— 检查点永远到不了，让片永不触发。</para>
        ///
        /// <para>而收尾期恰恰是最慢的时候，也是唯一需要让片的时候。
        /// 按字节触发等于"越快越容易触发、越慢越不触发"，方向完全反了。</para>
        /// <para>改成按时间：每 200ms 看一次，代价只是读两个 Interlocked 计数器。</para>
        /// </summary>
        private const int YieldCheckMs = 200;

        /// <summary>
        /// 判定"整体限速"所需的最少有效样本数。
        ///
        /// 启动初期只有零星几个连接跑够了年龄（其余还在建连/错峰延迟中），
        /// 此时 1/1 路慢就会被判成"整体慢"——样本太少，结论不可靠。
        /// 少于这个数就只做抢占、不做整体限速判定。
        /// </summary>
        private const int PreemptOverallSlowMinSamples = 4;

        /// <summary>
        /// 「互助」时，一个分片至少要剩这么多字节才值得被接管（2026-11-10 新增）。
        /// <para>对齐 Gopeed 的 <c>minRangeSize = 256KB</c> / <c>quarkRangeSize = 64KB</c>。
        /// 取 64KB：网盘 CDN 单连接速率本就只有几十~几百 KB/s，
        /// 门槛太高会导致收尾期明明还有 186KB 的大长尾却没人帮。</para>
        /// </summary>
        private const long HelpMinRemainBytes = 64 * 1024;

        /// <summary>
        /// 「互助」的**绝对下限**：低于这个剩余量连 ETA 判据都不必算（2026-11-21 新增）。
        ///
        /// <para>【为什么必须有第二个门槛】<see cref="HelpMinRemainBytes"/> 原来是**唯一**门槛，
        /// 且写在判据最前面 `if (left &lt; HelpMinRemainBytes) continue;` ——
        /// 于是收尾末期大量「各剩 30~60KB」的分片在那里就被跳过，
        /// 后面更聪明的 ETA 判据**一次都执行不到**，互助整体失效：
        /// worker 无片可接只能空转（activeConns 掉到 0），
        /// 那几片几十 KB 的活被慢连接攥着慢慢磨 —— 正是用户看到的
        /// 「最后阶段连接数断崖下降 + 速度掉」。</para>
        ///
        /// <para>【怎么对齐 Gopeed】它的 helpOtherConnection 里判据是**并列**的：
        /// <c>remain &gt; minimum(1MB) || adaptive &amp;&amp; tail.slow(remain, now)</c>，
        /// 而 <c>slow()</c> 自己的下限只有 <c>2 * tailMinRangeSize = 32KB</c>。
        /// 也就是说"剩余小但很慢"照样值得帮，不会被大门槛提前否掉。
        /// 这里取同样的 16KB（= Gopeed 的 tailMinRangeSize），
        /// 低于它才真的不值得切（切出来的两半各 8KB，请求开销大于收益）。</para>
        /// </summary>
        private const long HelpAbsoluteMinBytes = 16 * 1024;

        /// <summary>
        /// 一个分片超过这么久没有新字节落盘，就认为"这一路被卡住了"，值得别的 worker 接管
        /// （2026-11-10 新增）。
        /// <para>对齐 Gopeed 的 <c>tailWarmup = 750ms</c> + <c>tailTargetTime = 3s</c> 思路：
        /// 它判的是"按当前速率还要磨多久"，这里用一个更直白的等价信号 ——
        /// **多久没有新字节落盘**。取 3 秒：正常慢速连接每 3 秒至少会写入几 KB
        /// （实测 CDN 最差也有 ~600B/s，3 秒 ≈ 2KB，远大于 0）。</para>
        /// </summary>
        private const int HelpSlowIdleMs = 3000;

        /// <summary>
        /// 互助判据的「预计还要磨多久」阈值（2026-11-15 学 Gopeed 的 tailTargetTime=3s）。
        /// <para>按当前速率算，某片预计还要 &gt; 这个秒数才值得被接管。
        /// 比"多久没写入"聪明的地方：**慢但在写**的连接（实测 4KB/10 秒）
        /// 照样会被判为"值得帮"——旧的"无写入"判据抓不到它。</para>
        /// </summary>
        private const int HelpEtaSeconds = 3;

        /// <summary>
        /// 把"长尾分片"切细，喂给空转的 worker（2026-11-09 新增）。
        ///
        /// <para>【它解决什么】用户日志的铁证：
        /// <c>[诊断·收尾] 剩3片/567KB 活跃=3/36 速度=1.9KB/s</c>，
        /// 三片各剩 186KB，而 33 个 worker 全闲着。
        /// 一片只能被一个 worker 下，所以不切细就永远只有 3 路在跑。</para>
        ///
        /// <para>【为什么不能靠 worker 内的让片】那个检查在 ReadAsync 之前，
        /// 而实测单次读会阻塞 29 秒 → 检查节拍被网络绑架，实际几乎不触发。
        /// 这个函数由 reporter 循环（稳定 200ms）调用，不受阻塞影响。</para>
        ///
        /// <para>【与 worker 内让片的区别】worker 内的让片要处理"我正在读的这片"，
        /// 所以必须掐断自己；这里切的是**没有被任何 worker 认领的那部分尾部**，
        /// 不需要掐断任何人。具体做法：</para>
        /// <list type="number">
        /// <item>找出所有未完成片；</item>
        /// <item>对每一片，把它"尚未被认领的尾部"切出来 —— 即从 <c>W</c> 之后开始切，
        ///       但**只切出后面若干份**，自己保留第一份继续下；</item>
        /// <item>新片进队列，闲着的 worker 立刻来领。</item>
        /// </list>
        ///
        /// <para>⚠️ 安全性：只改 <c>part.E</c>（收缩）与追加新片，**不动任何已写字节 W**。
        /// 旧片在收缩前发出、正在接收的响应会多送一些数据 —— 但写入循环有"实时边界截断"
        /// 保护（见那处注释），超出部分直接丢弃，不会重复计数。</para>
        /// </summary>
// GeZi 新的 TryHelpOtherPart（对齐 Gopeed helpOtherConnection）
        /// <summary>
        /// 空闲 worker 主动去「帮」一个还没下完的分片（2026-11-10 重写，对齐 Gopeed）。
        ///
        /// <para>【为什么彻底重写】原实现 <c>ShrinkLongTailParts</c> 由 reporter 循环
        /// 事后切分片，有两个致命缺陷：
        /// ① 它切出来的是**新的分片**，需要别的 worker 再从队列领 ——
        ///    而收尾期空转的 worker 早已回家（见 WorkerIdleGiveUpMs），切了没人领；
        /// ② 判据是**绝对大小**，分不清"剩 4MB 但要磨 400 秒"和"剩 20KB 只需 2 秒"。</para>
        ///
        /// <para>【Gopeed 的做法】worker 干完自己的活**不退出**，转而调用本函数：
        /// 找一个"还没下完"的分片，把它的**剩余部分切一半**过来自己下。
        /// 原主只收缩右边界（<c>part.E</c>），**不需要重下任何已下部分**。
        /// 参考 <c>internal/protocol/http/fetcher.go:735 helpOtherConnection()</c>。</para>
        ///
        /// <para>【三个必须守住的不变量】（照抄 Gopeed 的注释，都是它踩过的坑）
        /// <list type="number">
        /// <item>改 <c>part.E</c> 必须在 <paramref name="splitLock"/> 内 ——
        ///       否则两个 worker 会认领同一批字节。</item>
        /// <item>原主正在写的那一片，**只能收缩右边界**，不能改 <c>S</c> 或 <c>W</c>。</item>
        /// <item>接手的新分片必须是**独立新片**（追加到 plan.Parts），
        ///       不能原地改写，否则 .qmeta 的 W 对不上。</item>
        /// </list></para>
        ///
        /// <para>⚠️ 与 Gopeed 的差异：Gopeed 的 <c>connection.Chunk</c> 是原地改的，
        /// 因为它没有 .qmeta 这种"固定分片 + 每片已写字节"的续传账本。
        /// GeZi 必须保持"区间只切细不重排、已有 W 全部保留"，所以这里
        /// **收缩原片 + 追加新片**，语义等价但对 .qmeta 安全。</para>
        /// </summary>
        /// <param name="partLastMs">
        /// 每个分片最后一次写入的时间戳（NowMs）。用于判断"这一路是不是卡住了"。
        /// 传 null 则只按剩余量判断。
        /// </param>
        /// <returns>true = 已接管一个分片，调用方应立刻回去下它；false = 没人需要帮。</returns>
        private bool TryHelpOtherPart(
            DownloadPlan plan,
            System.Collections.Concurrent.ConcurrentQueue<int> queue,
            object splitLock,
            int selfIdx, int workerCount, int partCapacity,
            long[] partLastMs,
            System.Collections.Concurrent.ConcurrentDictionary<int, byte> abandonedParts = null,
            long[] partBytesAtSample = null,
            long[] partSampleMs = null)
        {
            if (plan == null || workerCount <= 1) return false;

            long nowMs = NowMs();
            int target = -1;
            long maxRemain = 0;

            // ---- 第一遍：挑一个"最值得帮"的分片（只读快照，不加锁）----
            //
            // 判据照抄 Gopeed 的 tailSample.slow()：不是"速度低于 X"，
            // 而是"**这一路还要磨多久**"。这个差别很关键：同样 10KB/s，
            // 剩 4MB 要磨 400 秒（该帮），剩 20KB 只需 2 秒（不该管）。
            // 用绝对速度阈值会把后者也判成故障 —— 那正是 crawl 反复误杀任务的原因。
            for (int i = 0; i < plan.Parts.Count; i++)
            {
                if (i == selfIdx) continue;
                // 【2026-11-15】放弃的片不再接管（它是重试耗尽的，接了还是白搭）
                if (abandonedParts != null && abandonedParts.ContainsKey(i)) continue;
                var p = plan.Parts[i];
                long sz = p.E - p.S + 1;
                long left = sz - Volatile.Read(ref p.W);
                if (left <= 0) continue;                      // 已完成
                // 【2026-11-21 修·关键】这里原来用 HelpMinRemainBytes(64KB) 做**硬过滤**，
                // 把收尾期大量「各剩 30~60KB」的分片提前跳过 → 下面更聪明的 ETA 判据
                // 永远执行不到 → 互助整体失效 → worker 空转（activeConns=0）、
                // 剩几片被慢连接磨着，正是"最后阶段连接数断崖 + 速度掉"的成形机制。
                // 改用绝对下限 16KB（对齐 Gopeed 的 tailMinRangeSize），
                // 让"剩余小但很慢"的片也能被接管；是否值得帮交给下面的并列判据。
                if (left < HelpAbsoluteMinBytes) continue;    // 太小，切了纯亏

                // 剩余量够大 → 直接值得帮
                bool worthHelping = left >= 2 * HelpMinRemainBytes;
                if (!worthHelping)
                {
                    // 【2026-11-15 学 Gopeed·判据升级】Gopeed 的 tailSample.slow() 判的是
                    // 「按当前速率还要磨多久」（>3 秒就值得帮），而不是「多久没写入」。
                    //
                    // 【为什么必须换】用户实测日志里那批连接是「一次 ReadAsync 花 8~14 秒
                    // 才返回 4096 字节」≈400 B/s —— 它**一直在写**，只是极慢。
                    // 旧的「3 秒无写入」判据抓不到它（它每秒都在写一点点），
                    // 于是这种连接就攥着片慢慢磨，整任务被它拖住。
                    //
                    // 新判据：剩余量 / 速率 > 3 秒 → 值得帮。同样 10KB/s，
                    // 剩 4MB 要磨 400 秒（该帮），剩 20KB 只需 2 秒（不该管）。
                    double bps = EstimatePartBps(plan, i, nowMs, partBytesAtSample, partSampleMs);
                    if (bps >= 0)
                    {
                        double etaSec = bps > 1 ? left / bps : double.MaxValue;
                        // 【2026-12-14 对齐 Gopeed tail.slow】speed<=0 直接判慢（不靠 ETA）。
                        if (bps <= 1 || etaSec > HelpEtaSeconds) worthHelping = true;
                    }
                    else
                    {
                        // 🚨【2026-12-14 修·"曾经快现在 1B/s 不被判慢"漏洞】
                        // gopeed tail.slow() 的注释："Include a recent stall instead of
                        // trusting an older fast sample forever"——bps<0 表示最近窗口
                        // **没有新字节**（stall 或采样不足），此时不该退回"3 秒无写入"
                        // 旧判据（慢连接每秒写一点点就能绕过），而应在距上次有效写入
                        // 超过约 1 秒（对齐 tailWarmup/采样窗口）时直接判值得帮。
                        long lastMs = 0;
                        try { lastMs = Volatile.Read(ref partLastMs[i]); } catch { }
                        if (lastMs > 0 && nowMs - lastMs >= 1000)
                            worthHelping = true;                       // 最近窗口零写入 → 直接判慢
                        else if (lastMs > 0 && nowMs - lastMs >= HelpSlowIdleMs)
                            worthHelping = true;                       // 兜底旧判据
                    }
                }
                if (!worthHelping) continue;

                if (left > maxRemain) { target = i; maxRemain = left; }
            }

            if (target < 0) return false;

            // ---- 第二遍：加锁复核 + 切一半（照 Gopeed 的 double-check）----
            lock (splitLock)
            {
                if (plan.Parts.Count >= partCapacity) return false;

                var p = plan.Parts[target];
                long w = Volatile.Read(ref p.W);
                long remain = (p.E - p.S + 1) - w;
                // 【2026-11-21】复核门槛同步降到绝对下限：第一遍已经按 ETA 判过"值得帮"，
                // 这里若还用 64KB，收尾期那批 30~60KB 的慢片会在这里被二次否掉（白判一遍）。
                if (remain < HelpAbsoluteMinBytes) return false;   // 期间被别人下完了

                long takeBytes = remain / 2;                     // ★ 拿走一半
                // 切出来的两份各剩多少：低于 8KB 时代价大于收益
                if (takeBytes < HelpAbsoluteMinBytes / 2) return false;

                long oldEnd = p.E;
                long newS = oldEnd - takeBytes + 1;              // 新片接管后半段

                // 收缩原片右边界。**先改原片、再加新片** —— 顺序不能反：
                // 反了新片已进队列、可能被别的 worker 领走，
                // 而原片还没收缩 → 两者区间重叠 → 同一段下两遍（done 虚高）。
                p.E = newS - 1;
                if (p.E < p.S) { p.E = oldEnd; return false; }    // 整片未写，不切

                plan.Parts.Add(new PartPlan { S = newS, E = oldEnd, W = 0 });
                int newIdx = plan.Parts.Count - 1;
                queue.Enqueue(newIdx);

                // 【2026-12-14 日志精简】互助可能每秒触发多次，每 5 秒最多打一条。
                long helpNow = NowMs();
                long helpPrev = Interlocked.Read(ref _helpLogLastMs);
                if (helpNow - helpPrev >= 5000
                    && Interlocked.CompareExchange(ref _helpLogLastMs, helpNow, helpPrev) == helpPrev)
                {
                    Log?.Invoke(string.Format(
                        "[互助] worker#{0} 接管片{1} 后半段 → 新片{2}[{3}~{4}] {5}（该片原剩 {6}）。"
                        + "后续互助日志每 5 秒汇总一条。",
                        selfIdx, target, newIdx, newS, oldEnd, Fmt(takeBytes), Fmt(remain)));
                }
            }

            return true;
        }

        /// <summary>
        /// 估算某个分片的瞬时速率（B/s），供互助判据判断"这一路还要磨多久"
        /// （2026-11-15 学 Gopeed 的 tailSample）。
        ///
        /// <para>【数据来源】reporter 每秒把"每片已写字节 + 采样时刻"记进
        /// <paramref name="bytesAtSample"/> / <paramref name="sampleMs"/>，
        /// 这里用「当前 W − 上次采样 W」/ 时间差 得到最近约 1 秒的速率。
        /// 返回负数表示样本不足（刚接手、刚采样、或读不到），调用方退回旧判据。</para>
        /// </summary>
        private static double EstimatePartBps(DownloadPlan plan, int i, long nowMs,
            long[] bytesAtSample, long[] sampleMs)
        {
            if (plan == null || bytesAtSample == null || sampleMs == null
                || i < 0 || i >= plan.Parts.Count || i >= bytesAtSample.Length) return -1;
            try
            {
                long t0 = Volatile.Read(ref sampleMs[i]);
                long b0 = Volatile.Read(ref bytesAtSample[i]);
                if (t0 <= 0 || nowMs <= t0) return -1;
                long dtMs = nowMs - t0;
                if (dtMs < 400) return -1;                 // 样本太新，等下一轮采样
                long cur = Volatile.Read(ref plan.Parts[i].W);
                long delta = cur - b0;
                if (delta < 0) return -1;                  // 让片/重置等异常态，不参与判定
                return delta * 1000.0 / dtMs;
            }
            catch { return -1; }
        }

        // ==================== 【2026-11-17 新增·防线一】分片重下对比 ====================

        /// <summary>
        /// 把分片 <paramref name="idx"/> 按当前 plan 区间**重下到 {part}.recheck**，
        /// 与现有分片比 SHA1，择一保留。返回是否替换了内容。
        ///
        /// <para>【为什么是"重下对比"而不是"直接重下"】单凭"分片含大零段"不能定罪 ——
        /// 合法文件也可能含零段（ISO padding、store 模式 zip 里的空数据）。
        /// 同 Range 重下两次内容一致 ⇒ **源数据本来如此**，放行。这是零误报的关键。</para>
        ///
        /// <para>【为什么不改 done 计数】原地重下对比：只动 `{part}.recheck` 临时文件，
        /// 比较后择一改名，完全不碰 `part.S/E/W` —— 与让片（TryYieldTailOfPart）、
        /// 窃取（SplitLongestPartIfNeeded）零冲突，也不会让进度超过 100%。</para>
        /// </summary>
        private async Task<bool> ReDownloadPartForCompareAsync(
            string url, Dictionary<string, string> headers, PartPlan part,
            string partsDir, int idx, CancellationToken ct)
        {
            string pp = PartPath(partsDir, idx);
            string tmp = pp + ".recheck";
            try
            {
                var h = new Dictionary<string, string>(headers)
                {
                    ["Range"] = "bytes=" + part.S + "-" + part.E,
                };
                using (var req = BuildRequest(HttpMethod.Get, url, h))
                using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    int code = (int)resp.StatusCode;
                    if (code != 200 && code != 206)
                        throw new IOException("重下对比失败：HTTP " + code);
                    using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                               FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
                    {
                        var buf = new byte[1024 * 1024];
                        long remain = part.E - part.S + 1;
                        while (remain > 0)
                        {
                            int n = await src.ReadAsync(buf, 0, (int)Math.Min(buf.Length, remain), ct).ConfigureAwait(false);
                            if (n <= 0) throw new IOException("重下对比：源提前结束");
                            await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            remain -= n;
                        }
                    }
                }

                string h1 = Sha1OfFile(pp), h2 = Sha1OfFile(tmp);
                if (!string.Equals(h1, h2, StringComparison.Ordinal))
                {
                    // 两次内容不同 → 原分片确实坏了，采用新下的这份。
                    try { File.Delete(pp); } catch { }
                    File.Move(tmp, pp);
                    Log?.Invoke("[完整性] 重下内容与原分片不同 → 原分片损坏，已替换为正确内容。");
                    return true;
                }
                // 两次一致 → 源数据本来如此。
                return false;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>算文件 SHA1（分片 15~30MB，几十毫秒级）。</summary>
        private static string Sha1OfFile(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete, 1024 * 1024,
                           FileOptions.SequentialScan))
                using (var sha = System.Security.Cryptography.SHA1.Create())
                {
                    var hash = sha.ComputeHash(fs);
                    var sb = new System.Text.StringBuilder(hash.Length * 2);
                    foreach (var b in hash) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }


        /// <para>【为什么需要】原有的"动态窃取 + 尾部收缩"都只在**领片那一瞬间**生效。
        /// 一旦某条连接拿到一个大片开始读，中途就再也不会切 —— 于是当其他连接都下完、
        /// 只剩这一条在磨时，总速度会崩到几 B/s。用户实测：「UC网盘的 又出现 尾部掉速
        /// 而且只有一个连接」，截图显示 1/11 连接、7 B/s、进度 96%。</para>
        ///
        /// <para>⚠️⚠️【2026-11-09 血的教训：这个函数原来会破坏数据】
        /// 原做法是"原地改 <c>part.E</c>，把后半段作为新片追加进队列"。
        /// 听起来无损（只改右边界、不动 W），**但它忽略了已经发出去的 HTTP 请求**：
        /// 响应头里的 Range 是**发请求那一刻**的 part.E，让片把 part.E 改小之后，
        /// 服务端仍按旧范围把数据一路送到底，而写入循环当时**完全不检查边界** ——
        /// 于是被让出去的那段数据在【自己】这里又写了一遍，
        /// 用户看到「31.34 MB / 29.49 MB」（已下载超过总大小），
        /// 新片还会再下一遍同样区间，最后 done 虚高、进度卡 100% 速度归 0。
        ///
        /// <para>【YunX 为什么没这问题】看它的 DownloadManager：
        /// <c>val range = elasticAllocator.take()</c> 拿到的是**不可变 LongRange**，
        /// worker 全程不改它；需要换人时是 <c>preempt</c> 置位 + <c>call.cancel()</c>
        /// **掐断连接**，把"剩余部分"重新排队，由**新连接**从已收字节续传。
        /// 也就是说：**它从不修改一个已经发出请求的片段的边界**，只重新分配。</para>
        ///
        /// <para>【现在的做法·对齐 YunX】不再原地改 <c>part.E</c>。
        /// 改为：把"本片尚未下载的部分"整体登记成一个新片放进队列，
        /// 然后**掐断本 worker 的当前请求**（<c>cancelled</c> 语义走 partToken），
        /// 让它回到领片循环 —— 它下次领到的可能就是刚切出去的一小块，
        /// 也可能别人先领走。整个过程**没有任何已发出的 Range 被修改**。</para>
        ///
        /// <para>【触发条件】同时满足：
        /// ① 活跃连接数明显低于 workerCount（说明确实有空转的 worker）；
        /// ② 本片剩余量够切（≥ <see cref="YieldMinRemainBytes"/>）；
        /// ③ 队列里没多少活（否则新片排不上队，等于白切）。</para>
        /// </summary>
        /// <returns>true 表示已经让片并掐断了当前请求，调用方必须放弃本片、回去重新领片。</returns>
        private bool TryYieldTailOfPart(
            DownloadPlan plan, PartPlan part, int idx,
            System.Collections.Concurrent.ConcurrentQueue<int> queue, object splitLock,
            int activeNow, int workerCount, int[] partCapacityBox = null,
            CancellationTokenSource selfCts = null)
        {
            try
            {
                if (plan == null || part == null) return false;
                if (workerCount <= 1) return false;

                // ① 有多少条连接真的在跑？
                int act = activeNow;
                // 活跃数已达到 workerCount 的 3/4 就不必让 —— 说明大家都有活干
                if (act * 4 >= workerCount * 3) return false;

                // ③ 队列里还有活 → 新片排不上队，切了也没人来领
                if (queue.Count > 0) return false;

                // ② 本片还剩多少
                long have = Volatile.Read(ref part.W);
                long remainHere = (part.E - part.S + 1) - have;
                // 【2026-11-21】门槛与互助对齐到 16KB：收尾末期本片常只剩几十 KB，
                // 用 64KB 判会直接 return false → 让片在最后阶段完全失效，
                // 空转连接无活可领（activeConns 掉到 0），只剩慢连接磨最后几片。
                if (remainHere < HelpAbsoluteMinBytes) return false;

                // ---- 对齐 YunX：不修改已发出请求的边界，而是"交出剩余部分 + 掐断自己" ----
                //
                // 把 [cutAt, 原E] 整体作为一个新片放回队列。**原片不改**（part.E 保持不变），
                // 这样即便当前请求还在收数据，它写进去的位置也仍然合法；
                // 我们随后掐断它，新片由别的 worker 从头下。
                //
                // 代价：当前请求已收到但尚未写入的缓冲区数据会被丢弃（≤ 一个 buf，64KB 级），
                //       可接受；正确性远比这点重传重要。
                long cutAt = part.S + have;
                if (cutAt > part.E) return false;

                // 均分成若干份喂饱空转连接（照搬 YunX 的 remaining / workers，下限 64KB）
                int idleWorkers = Math.Max(1, workerCount - act);
                long tailBytes = part.E - cutAt + 1;
                int wantSlices = idleWorkers;
                long sliceBytes = tailBytes / Math.Max(1, wantSlices);
                // 【2026-11-21】切片下限从 64KB 降到 16KB（对齐 Gopeed 的 tailMinRangeSize）：
                // 收尾末期本片常只剩 20~60KB，64KB 下限会让 wantSlices 算成 0 → 直接 return false，
                // 于是"剩最后几片、空转连接一大堆"这个最需要让片的时刻反而让不出去。
                if (sliceBytes < HelpAbsoluteMinBytes)
                {
                    sliceBytes = HelpAbsoluteMinBytes;
                    wantSlices = (int)Math.Min(idleWorkers, tailBytes / sliceBytes);
                    if (wantSlices < 1) return false;
                }

                int added = 0;
                long s2 = cutAt;
                for (int k = 0; k < wantSlices && s2 <= part.E; k++)
                {
                    long e2 = (k == wantSlices - 1) ? part.E : Math.Min(part.E, s2 + sliceBytes - 1);
                    if (e2 < s2) break;
                    lock (splitLock)
                    {
                        if (partCapacityBox != null && plan.Parts.Count >= partCapacityBox[0]) break;
                        plan.Parts.Add(new PartPlan { S = s2, E = e2, W = 0 });
                        queue.Enqueue(plan.Parts.Count - 1);
                    }
                    added++;
                    s2 = e2 + 1;
                }

                if (added == 0) return false;

                Log?.Invoke(string.Format(
                    "[让片] 活跃连接 {0}/{1} 偏低，本片剩余 {2} 字节，切出 {3} 片给空转连接（每片约 {4}），本连接重新排队",
                    act, workerCount, remainHere, added, Fmt(sliceBytes)));

                // ★ 关键：掐断自己的当前请求，回到领片循环。
                //   不这么做的话，本片 part.E 没变，当前连接会继续把整片下完 ——
                //   而切出去的片也会被别的 worker 下，同一区间下两遍（正是 31.34/29.49 的成因）。
                //
                // 【为什么这时改 part.E 是安全的】与旧版的根本区别：
                //   旧版在**请求还在接收数据**的时候就改 part.E，响应继续按旧 Range 送，
                //   写入循环还不知道 → 数据重复写、done 虚高。
                //   现在我们先 selfCts.Cancel() **掐断响应流**，再收缩边界，
                //   此刻已不可能有任何字节再写进本片。
                //   收缩后 part.W == part.E-part.S+1，本片自然满足"已完成"，
                //   AllPartsDone() 不会因此永远为 false，catch 分支也不会把它重新入队。
                try { selfCts?.Cancel(); } catch { }

                long newEnd = cutAt - 1;
                if (newEnd >= part.S)
                {
                    part.E = newEnd;                 // 剩余部分已全部交给新片
                    // 收缩后若 W 已超过新长度（收缩前写了超出的部分），同步归位
                    long szNew = part.E - part.S + 1;
                    if (Volatile.Read(ref part.W) > szNew)
                        Volatile.Write(ref part.W, szNew);
                }
                else
                {
                    // 🚨【2026-11-09 修·1 字节分片】一个字节都没写过 = 整片都让出去了。
                    // 原来写 `part.E = part.S; part.W = 0;` → 范围 [S,S] 长度 1 字节且 W=0，
                    // 于是产生 `片N[0 B/1 B]` 这种畸形分片：worker 会去请求那 1 字节，
                    // 而它早已被新片覆盖 → 两个请求抢同一字节，且慢速时磨很久，
                    // AllPartsDone() 永远不成立（用户日志里反复出现 0 B/1 B）。
                    // 正解：直接标记整片已完成。
                    Volatile.Write(ref part.W, part.E - part.S + 1);
                }

                return true;
            }
            catch { /* 让片是优化，失败不影响下载 */ }
            return false;
        }

        /// <summary>
        /// 单调毫秒时钟。
        /// 不用 Environment.TickCount：它是 int，49.7 天回绕，
        /// 本项目是长时间运行的下载器，不做无谓的回绕处理。
        /// </summary>
        private static long NowMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        // ==================== 对端 IP 诊断 ====================
        //
        // 移植自 Python Flet 版 FastDownloader 的 _peer_ip()：它把每条连接的对端 IP
        // 记下来，汇总成「命中 IP N 个: 1.2.3.4 x40, 5.6.7.8 x20」。
        //
        // 为什么这个指标重要：CDN 靠 DNS 把同一域名解析到**多个边缘节点 IP**，
        // 而限速策略很可能绑定在节点上。
        //   - 64 条连接全撞同一个 IP → 被同一节点统一压制
        //   - 分散到多个 IP → 才有机会各吃各的配额
        //
        // ⚠️ 这也解释了「慢连接抢占」为什么有时无效：若所有连接都撞同一 IP，
        //    抢占后重连还是同一个节点。两者是**协同**关系 ——
        //    `DnsRefreshTimeout = 0` 让重连有机会换 IP，抢占才有意义。
        //
        // net48 的 HttpClient 不暴露 socket，但 ServicePoint.BindIPEndPointDelegate
        // 的 remoteEndPoint 参数就是「本次连接的目标地址」。**已实测**（tmp-ip/）：
        //   ① 回调确实被调用（并发 16 个请求 → 32 次回调）
        //   ② 返回 null **不影响**连接建立（A/B 对照：设与不设，成功率完全一致）
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>>
            _peerIpByHost = new ConcurrentDictionary<string, ConcurrentDictionary<string, int>>(
                StringComparer.OrdinalIgnoreCase);

        /// <summary>清掉该 host 的历史统计，避免跨任务累积。</summary>
        private static void ResetPeerIpTracking(string url)
        {
            try
            {
                ConcurrentDictionary<string, int> _;
                _peerIpByHost.TryRemove(new Uri(url).Host, out _);
            }
            catch { }
        }

        /// <summary>为指定 URL 的 ServicePoint 挂上对端 IP 统计（幂等）。</summary>
        private static void EnsurePeerIpTracking(string url)
        {
            try
            {
                var uri = new Uri(url);
                var sp = ServicePointManager.FindServicePoint(uri);
                if (sp.BindIPEndPointDelegate != null)
                    return;   // 该 ServicePoint 已经挂过了

                string host = uri.Host;
                sp.BindIPEndPointDelegate = (s, remote, retry) =>
                {
                    try
                    {
                        if (remote != null)
                        {
                            var bag = _peerIpByHost.GetOrAdd(host,
                                _ => new ConcurrentDictionary<string, int>());
                            bag.AddOrUpdate(remote.Address.ToString(), 1, (k, v) => v + 1);
                        }
                    }
                    catch { }
                    return null;   // 用系统默认绑定（返回 null 安全，已实测）
                };
            }
            catch { }
        }

        /// <summary>
        /// 对端 IP 命中分布（按连接数降序，最多列 4 个）。返回空串表示还没有样本。
        /// </summary>
        private static string DescribePeerIps(string url)
        {
            try
            {
                ConcurrentDictionary<string, int> bag;
                if (!_peerIpByHost.TryGetValue(new Uri(url).Host, out bag) || bag.Count == 0)
                    return "";

                var top = bag.OrderByDescending(kv => kv.Value).Take(4)
                             .Select(kv => kv.Key + " x" + kv.Value);
                return string.Format("命中 IP {0} 个: {1}", bag.Count, string.Join(", ", top));
            }
            catch { return ""; }
        }

        /// <summary>
        /// 重试抖动用的随机源。
        ///
        /// 【为什么不用一个实例字段的 Random】原注释写"每个下载器实例独占一份即可"，
        /// 这是**错的**：一个实例里会同时跑最多 512 个 worker，而 System.Random
        /// 不是线程安全的。并发调用 NextDouble() 会互相踩内部状态，
        /// 导致"抖动"退化成同步退避（多个 worker 算出相近的延迟），
        /// 在限流场景下恰好会促成重试风暴 —— 正是抖动要避免的事。
        ///
        /// net48 没有 Random.Shared，所以用 ThreadStatic：每个线程一份，
        /// 无锁、无竞争。种子用线程 id + 时间混合，保证各线程不同。
        /// </summary>
        [ThreadStatic]
        private static Random _tlsRng;

        /// <summary>取当前线程的随机源（首次访问时惰性创建）。</summary>
        private static Random Rng
        {
            get
            {
                var r = _tlsRng;
                if (r == null)
                {
                    unchecked
                    {
                        int seed = Environment.TickCount * 31
                                 + Thread.CurrentThread.ManagedThreadId * 17
                                 + Guid.NewGuid().GetHashCode();
                        r = new Random(seed);
                    }
                    _tlsRng = r;
                }
                return r;
            }
        }

        /// <summary>是否属于"重试还有意义"的瞬时故障状态码。</summary>
        private static bool IsTransientStatus(int code)
        {
            // 408 超时、429 限流、5xx 服务端故障 —— 都值得退避后重试。
            return code == 408 || code == 429 || (code >= 500 && code <= 599);
        }

        /// <summary>
        /// 人类可读的字节数（仅用于诊断日志）。
        /// 【必须用 InvariantCulture】否则在土耳其/德语等区域设置下，
        /// 小数点会被渲染成逗号（"1,50 MB"），日志解析脚本按 '.' 切分会直接挂掉。
        /// 日志格式属于对外契约的一部分，不能随用户区域设置漂移。
        /// </summary>
        private static string Fmt(long bytes)
        {
            var ci = CultureInfo.InvariantCulture;
            // 【2026-11-10 改回 1024】与 UI 的 Util.FormatSize 统一口径。
            //
            // 历史：2026-10-06 曾改成 1000 进制，理由是「与夸克分享页对齐」
            // （当时反馈「明明9gb只下了8.99gb」）。
            // 但 2026-11-10 用户拿 **Windows 资源管理器** 核对时，本程序写 6.15 MB、
            // 资源管理器写 5.9M —— 用户第一反应是"文件大小不对/传错了"。
            //
            // 裁决：用户日常核对的参照物是资源管理器，不是分享页。
            // 大小统一 1024 进制；速率另走 1000 进制（Util.FormatSpeed）。
            // 这里是下载日志文本，跟界面同一口径，避免两处数字对不上。
            if (bytes < 1024) return bytes.ToString(ci) + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("F1", ci) + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("F2", ci) + " MB";
            return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("F2", ci) + " GB";
        }

        /// <summary>
        /// 速度平滑的时间常数（秒）。**想调速度显示的"稳/灵"就改这一个值。**
        /// 调大 → 读数更稳、但更迟钝；调小 → 更灵敏、但更抖。
        /// </summary>
        private const double SpeedTauSec = 1.5;

        /// <summary>
        /// 进度上报给 UI 的最小间隔（毫秒）。
        ///
        /// 采样循环本身仍是 200ms —— 停滞看门狗需要这个精度来及时发现"完全没数据"。
        /// 但**上报**没必要那么密：每次 Report 都会往 UI 线程投递一次回调，
        /// 而 WPF 的 UI 是单线程，512 并发下这些投递会持续挤占它。
        ///
        /// 参考 Python Flet 版：它是 **1 秒**上报一次。取 500ms 是折中 ——
        /// 进度条仍足够跟手，投递量降到 1/2.5。
        /// </summary>
        private const int ProgressReportMs = 500;

        /// <summary>
        /// 下载速度估计器：指数加权移动平均（EWMA）。
        ///
        /// 为什么换掉原来「最近 2 秒共传了多少字节」的滑动窗口：
        ///  - 窗口法对窗内样本等权，而窗外的样本会**整块**掉出去 ——
        ///    一个慢片段滑出窗口的瞬间读数会突然跳一下，看着像网络在抖，其实是算法在抖。
        ///  - 窗口长度还和采样周期硬绑定，改采样频率就等于改了平滑程度。
        ///  - EWMA 只要 O(1) 内存、不需要队列；而且"越近的样本权重越大"是连续表达的，
        ///    没有窗口边缘那种台阶。
        ///
        /// 平滑强度用**时间常数** τ 表达，而不是直接写死 α：
        ///     α = 1 - exp(-Δt / τ)
        /// 这样采样周期从 200ms 改成 100ms 时平滑程度不变。
        /// （若直接写死 α，采样一快就等于把平滑削弱了一半，属于隐蔽的行为漂移。）
        /// τ 的物理含义：速度发生阶跃后约 τ 秒追上 63%，约 3τ 秒追上 95%。
        /// </summary>
        /// <summary>
        /// 分批开连接（移植 **Gopeed 的 `slowStartController`** 思路，2026-10-24 从原版补回）。
        ///
        /// <para>【为什么二开版必须补回来】用户实测「设置 64 并发，大文件却只开起几路，
        /// 总速度才几百 KB/s，而原版基本能跑满」。逐字对比两个版本的
        /// <c>SegmentedDownloader.cs</c> 发现：原版有这道闸门，二开版<b>一行都没有</b>
        /// （<c>SlowStartGate</c> 出现次数：原版 6 处 / 二开版 0 处）。</para>
        ///
        /// <para>时间错峰只保证各 worker 的<b>发起</b>时间不同，
        /// 不保证前一批<b>已经建好连接</b>。若前一批握手慢（TLS 实测可达 1~4 秒），
        /// 后一批会在它们还没就绪时就涌上来 —— 结果仍是"一大群连接同时处于慢启动、
        /// 互相争抢带宽"，每个的拥塞窗口都涨不起来（实测「512 比 256 慢」就是这个）。</para>
        ///
        /// <para>把 worker 分成若干批；第 k 批在开跑前先等<b>前一批有一半连接就绪</b>
        /// （或等满超时 —— 避免前一批全军覆没时后面永远不动）。
        /// "就绪"的定义是<b>首次成功拿到 HTTP 响应</b>，那意味着 TCP+TLS 握手已完成。</para>
        /// </summary>
        private sealed class SlowStartGate
        {
            private readonly int _batchSize;
            private int _ready;                    // 已就绪连接数（首次响应成功）

            public SlowStartGate(int total)
            {
                // 批大小 = 总数的 1/8，夹在 [4, 64]：太小放行太慢，太大等于没分批。
                int b = total / 8;
                if (b < 4) b = 4;
                if (b > 64) b = 64;
                _batchSize = b;
            }

            /// <summary>第 index 个 worker 在开跑前等自己的批次放行。</summary>
            public async Task WaitTurnAsync(int index, CancellationToken ct)
            {
                int batch = index / _batchSize;
                if (batch == 0) return;            // 第一批直接放行

                // 等前一批的一半就绪；最多 3 秒（前一批全挂时也要放行，否则任务卡死）
                int need = Math.Max(1, batch * _batchSize / 2);
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (Volatile.Read(ref _ready) < need && DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }

            /// <summary>某个连接首次拿到响应时调用（每个 worker 只调一次）。</summary>
            public void MarkReady() { Interlocked.Increment(ref _ready); }
        }

        private sealed class SpeedMeter
        {
            private readonly double _tau;
            private double _ewma;
            private long _lastBytes;
            private DateTime _lastT;

            /// <summary>
            /// 建基线：速度是"增量 / 时间"，没有起点就算不出来，
            /// 所以必须在开始下载的那一刻把起始字节数与时间点记下来。
            /// </summary>
            public SpeedMeter(double tauSec, long startBytes, DateTime startTime)
            {
                _tau = tauSec > 0 ? tauSec : 1.0;
                _lastBytes = startBytes;
                _lastT = startTime;
            }

            /// <summary>喂一个「累计已下载字节数」采样点，返回平滑后的速度（字节/秒）。</summary>
            public double Sample(long totalBytes, DateTime now)
            {
                double dt = (now - _lastT).TotalSeconds;
                if (dt <= 0)
                    return _ewma;

                long delta = totalBytes - _lastBytes;
                if (delta < 0) delta = 0;      // 计数器只增不减，这里纯属防御
                double instant = delta / dt;

                double alpha = 1.0 - Math.Exp(-dt / _tau);
                if (alpha > 1.0) alpha = 1.0;

                // 还没有任何有效读数时直接落位，而不是从 0 慢慢爬 ——
                // 否则起播头几秒读数一直是零，看着像卡住了。
                // 只在"当前读数为 0"时走这条，所以下载中途的短暂停不会触发突跳。
                if (_ewma <= 0)
                    _ewma = instant;
                else
                    _ewma = alpha * instant + (1.0 - alpha) * _ewma;

                _lastBytes = totalBytes;
                _lastT = now;
                return _ewma;
            }
        }

        public SegmentedDownloader(int threads = 0, string ua = null, string referer = null, string cookie = "",
            WriteMode writeMode = WriteMode.SegmentedFiles, string partsRoot = null)
            : this(threads, DownloadContext.QuarkDefaults(cookie), writeMode, partsRoot)
        {
            // 兼容老调用点：ua/referer 显式给了就覆盖上下文里的默认值。
            // 这样既有代码行为分毫不差（夸克全局默认），新代码则走 DownloadContext 重载。
            if (!string.IsNullOrEmpty(ua)) _ctx.UserAgent = ua;
            if (!string.IsNullOrEmpty(referer)) _ctx.Referer = referer;
            _ua = _ctx.UserAgent;
            _referer = _ctx.Referer;
        }

        /// <summary>
        /// 【网盘抽象 P0】唯一推荐入口：身份全部由 <see cref="DownloadContext"/> 提供。
        ///
        /// <para>下载器不再读任何 <c>QuarkConstants</c> 身份常量 —— 换网盘只需换上下文。
        /// 这样 UC 的 <c>__pugs</c>、<c>drive.uc.cn</c> 的 Origin/Referer、
        /// <c>.uc.cn</c> 的 Cookie 种子域才能正确落到请求上。</para>
        /// </summary>
        public SegmentedDownloader(int threads, DownloadContext ctx,
            WriteMode writeMode = WriteMode.SegmentedFiles, string partsRoot = null)
        {
            _threads = Math.Max(1, threads > 0 ? threads : QuarkConstants.DownloadThreads);
            _ctx = ctx ?? DownloadContext.QuarkDefaults("");
            _ua = string.IsNullOrEmpty(_ctx.UserAgent) ? QuarkConstants.DlUa : _ctx.UserAgent;
            _referer = string.IsNullOrEmpty(_ctx.Referer) ? QuarkConstants.Referer : _ctx.Referer;
            _cookie = _ctx.Cookie ?? "";
            // 【2026-10-20】落盘方式已唯一化：共写同一文件（SharedFile）物理移除。
            // 多 worker 各自 seek 写同一文件 = 随机 I/O，机械盘上磁盘占用打满、下载被拖慢；
            // 独立分片全程顺序追加，机械盘/固态盘都友好，且天然支持边下边播。
            // 这里强制覆盖（而不是报错），保证老配置文件/老调用点仍能正常下载。
            _writeMode = WriteMode.SegmentedFiles;
            _partsRoot = string.IsNullOrWhiteSpace(partsRoot) ? null : partsRoot.Trim();
            _jar = new CookieContainer { Capacity = 500, PerDomainCapacity = 200 };
            SeedCookies(_jar, _cookie);
            bool useJar = !_ctx.DisableCookieJar;
            var handler = new HttpClientHandler
            {
                // ★ 【2026-11-02 实测】上下文声明 DisableCookieJar 时必须关掉自动装配。
                // 开着时 .NET 会用 handler 的 CookieContainer **覆盖**手工写的 Cookie 头，
                // 而那个容器可能没收到这份 Cookie → 发出去的请求没有登录态 →
                // UC 的 OSS 直接回 403「require login [auth not found]」。
                // 实测同一份头：UseCookies=true → 403，false → 206。
                UseCookies = useJar,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
                // 连接池必须随线程数放开，否则线程再高也只能干等空位
                MaxConnectionsPerServer = Math.Max(1024, _threads * 2),
            };
            // ⚠️ 只有 UseCookies=true 时才允许设 CookieContainer ——
            // .NET Framework 在 UseCookies=false 时设这个属性会抛
            // InvalidOperationException「必须将 UseCookies 属性设置为 true 才能使用此属性」。
            // （这个坑是端到端真跑时才炸出来的，只编译不跑看不出来。）
            if (useJar)
                handler.CookieContainer = _jar;
            // 代理策略统一交给 NetworkOptions：默认直连（避免本机代理/抓包工具
            // 接管 CDN 长连接），设置页显式开启「跟随系统代理」时才读 WinINET。
            NetworkOptions.ApplyTo(handler);
            // 🚨🚨【2026-11-09 修·尾部掉速的真正根因之一】
            // 原来这里是 `Timeout = Timeout.InfiniteTimeSpan` —— **完全禁用超时**。
            //
            // 【后果】网盘 CDN 在收尾期常把个别分片"挂着不给数据"（不发也不断开）。
            // 这种连接上 ReadAsync 会**无限期阻塞**，而 .NET Framework 的内容流读取
            // **不响应 CancellationToken**（本文件多处注释都记着这个事实）——
            // 于是抢占的 cts.Cancel() 也掐不断它，只能等 TCP 层自己超时（可达数分钟）。
            // 用户看到的就是：3/81 连接、0 B/s、剩 6 分 53 秒，久等不动。
            //
            // 【YunX 怎么做的】它的下载专用客户端（HttpClients.buildDownload）明确设了：
            //     .connectTimeout(15, TimeUnit.SECONDS)
            //     .readTimeout(60, TimeUnit.SECONDS)      ← 关键
            //     .writeTimeout(30, TimeUnit.SECONDS)
            // 所以被挂住的连接最多卡 60 秒就抛 IOException → 自动重试/抢占换链，
            // 尾部只是"慢一下"，不会像 GeZi 这样直接停死。
            //
            // 【为什么 HttpClient.Timeout 能解决】它是**总超时**，包含读取响应体的时间，
            // 到点会让 ReadAsync 抛 TaskCanceledException —— 这正是我们需要的"能中断的读"。
            // 单次请求超时是安全的：一个分片的 Range 请求本就不该超过几分钟。
            //
            // ⚠️ 取值不能太短：大分片在慢速链路上合法地需要较长时间。
            //    这里取 DownloadRequestTimeoutSec(300s=5分钟)，
            //    比 YunX 的 60 秒宽松（GeZi 单片可能达数 MB，YunX 弹性块多为 256KB~4MB）。
            //    真正的"挂住不给数据"5 分钟内必然触发；而正常慢速下载不会被误杀。
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(DownloadRequestTimeoutSec),
            };
        }

        /// <summary>
        /// 下载到 dest。返回 (成功?, 说明)。progress 由 IProgress 自动切回 UI 线程；
        /// cancel 取消、pause 暂停。
        ///
        /// 直链签名过期（401/403/412）会走一条自愈路径：调用 <see cref="LinkRefresher"/>
        /// 重新取一条直链，用新链接着下。**已下载的部分原样保留**，不重下。
        /// </summary>
        public async Task<DownloadResult> DownloadAsync(string url, string dest,
            IProgress<DownloadProgress> progress = null, CancellationToken cancel = default, PauseToken pause = null)
        {
            // 兜底：确保目标目录存在（调用方创建失败时这里再建一次）
            try
            {
                string dir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }
            catch { }

            var headers = BuildHeaders();

            // 【2026-10-25】清掉上一个任务残留的"预取链"。
            // 这个字段是实例级的，而一个 SegmentedDownloader 实例可能被
            // 多个任务复用（同一批下载）—— 不清的话，B 任务可能捡到
            // A 任务的直链，轻则 403，重则下到**错误的文件**。
            _prefetchedUrl = null;
            // 【2026-12-13】自动重下配额同样按任务重置（防跨任务串味）。
            _redownloadAttempted = false;
            // 【2026-12-14】GitHub 通道轮换配额按任务重置。
            _githubChannelRotated = false;
            // 【2026-12-14】日志节流计数按任务重置。
            _slowReconnectLogCount = 0;
            _slowReconnectLastSummaryMs = 0;
            _helpLogLastMs = 0;
            lock (_slowAcceptedLoggedParts) _slowAcceptedLoggedParts.Clear();

            // 【2026-10-22 诊断】用户实测"取链成功但速度一直是 0"。
            // 这里把**实际会发出去的头**打出来（Cookie 只打长度与键名，不打值），
            // 一眼就能看出是「没带 Cookie」还是「带了但 CDN 不认」。
            try
            {
                var keys = new List<string>();
                foreach (var kv in headers)
                {
                    keys.Add(kv.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                        ? "Cookie(" + (kv.Value == null ? 0 : kv.Value.Length) + "字节)"
                        : kv.Key);
                }
                Log?.Invoke("[诊断·下载] 即将下载 host=" + SafeHost(url)
                    + " 头=" + string.Join(",", keys.ToArray())
                    + " 线程=" + _threads
                    + " 写入模式=" + _writeMode);
            }
            catch { }

            // 对端 IP 诊断：每次任务开始时重置该 host 的统计，并确保采样已挂上。
            // 必须在**第一次请求之前**挂，否则首个连接不会被计入。
            ResetPeerIpTracking(url);
            EnsurePeerIpTracking(url);

            string msg;
            int refreshed = 0;
            var taskStart = DateTime.UtcNow;

            // ---- 主循环：失败后若是"签名过期"就重新取链，再用新链续传 ----
            // 为什么放在这一层而不是 worker 里：一次失效通常是全局的（整条直链过期），
            // 让所有 worker 各自去刷新只会打出一堆重复的取链接口调用；
            // 在这一层做，一次失败只换一次链，然后整个任务用新链重跑，
            // 分片规划与已写字节都从 .qmeta 里读回来，等于无损续传。
            while (true)
            {
                var (ok, m) = await AttemptAsync(url, dest, headers, progress, cancel, pause, taskStart).ConfigureAwait(false);
                if (ok)
                    return new DownloadResult { Ok = true };
                msg = m;

                // 【2026-10-20】刷新上限按文件大小**动态**算，不再写死 5。
                // 30GB 文件按 2MB/s 要 4 小时，而直链 TTL 只有 5~10 分钟 →
                // 需要 24+ 次刷新，固定 5 次会在中途耗尽，表现就是"卡在 99%"。
                int maxRefreshes = ComputeMaxLinkRefreshes(_lastProbedTotal);

                // 【2026-10-24 修：收尾阶段停滞也换链】
                //
                // 【用户实测】一个 97MB 的视频下到 99.0%（101.7MB / 102.7MB），
                // 只剩**最后一片 953KB** 时卡死：点恢复只显示 1/97 连接、速度恒为 0，
                // 45 秒后被看门狗判停滞、任务失败，再恢复又是同样结果 —— 死循环。
                //
                // 【根因】原来这里只在 `IsSignatureExpired(msg)` 时才换链。
                // 而停滞失败的消息是「网络停滞已中止（已保留断点…）」，
                // **不属于签名过期**，于是永远用同一条直链重试 ——
                // 而夸克 CDN 会把同一个 URL 稳定地调度到同一个慢节点上，
                // 重试多少次都是 0 B/s。
                //
                // 【为什么只在收尾阶段换】换链要发一次取链请求（含重新申请 stoken），
                // 下载途中偶发卡顿就换链会把请求量放大。而收尾阶段（只剩极少数
                // 分片在磨）换链成本极低、收益极大 —— 换一条链就换了节点。
                //
                // 「收尾阶段」的判据用 _lastRemainParts：它在看门狗判定停滞 /
                // 慢速爬行时被填入。0 = 未知/不是收尾，按"不是收尾"处理。
                //
                // ⚠️ 不能用 msg 里是否含 "stalled" 来判断 —— 失败消息实际是
                //    「网络停滞已中止（已保留断点…）」，并不含英文 stalled。
                //
                // 【2026-10-24 第二次修：阈值为啥不能再写死 4】
                // 收尾判据已改成"≤ max(3, 并发/8) 且 ≤32"（见 PreemptEndgameDivisor），
                // 这里若仍写死 4，就会出现：crawl 在"剩 6 片"时正确触发，
                // 但这里判 tailStall=false → **不换链** → 白中止一次，下次还是同一条死链。
                // 判据必须与抢占/爬行统一，否则三处各说各话。
                int tailLimit = Math.Min(PreemptEndgameInflightMax,
                    Math.Max(PreemptEndgameInflight, _lastWorkerCount / PreemptEndgameDivisor));
                // 【2026-11-15】收尾判定加**字节维度**：片数判据有盲区（用户实测剩 57 片
                // 每片只剩几十 KB —— 57 > 32 被判"不是收尾"，停滞中止后不换链直接失败）。
                // 剩余 ≤16MB 时无论多少片都按收尾处理 —— 换链成本（一次取链请求）
                // 远低于"换到新节点"的收益，磨几分钟不如立刻换。
                // 【2026-12-10 修·UC 大文件尾部断崖】字节判据放宽，覆盖"40MB 这种中间态"：
                // 用户实测 340.76MB / 256 线程，剩 40MB 时正好 30 片没下完 ——
                //   · 片数判据：tailLimit = max(3, 256/8) 封顶 32，剩 30 片卡在边界附近；
                //   · 旧字节判据：40MB > 16MB 不命中 → 判"不是收尾" → 不换链 → 13 B/s 磨死。
                // 新判据三选一（任一命中即收尾）：
                //   ① 剩余 ≤16MB（原判据保留）；
                //   ② 剩余 ≤64MB（绝对量兜底，覆盖 UC 这种"中间态"）；
                //   ③ 剩余 ≤总量 15%（相对量，适配超大文件；要求已下 >5%，防刚开始误判收尾）。
                // 换链成本只有一次取链请求，远低于"在坏节点上磨几小时"，宁可放宽。
                long remainBytes = _lastRemainBytes;
                long probedTotal = _lastProbedTotal;
                bool byteTail = remainBytes > 0
                    && (remainBytes <= 16L * 1024 * 1024
                        || remainBytes <= 64L * 1024 * 1024
                        || (probedTotal > 0
                            && remainBytes * 100 <= probedTotal * 15
                            && remainBytes < probedTotal * 95 / 100));
                bool tailStall = (_lastRemainParts > 0 && _lastRemainParts <= tailLimit)
                    || byteTail;

                // 【2026-12-14】GitHub 通道轮换：收尾停滞时把"镜像↔原始直链"互换一条，
                // 不依赖 LinkRefresher（GitHub 任务没有取链回调，原来在 :1601 直接 break，
                // 死在一条被限速的通道上）。轮换只改 URL，.qmeta 与分片原样续传。
                bool canRotate = IsGitHubChannel(url) && !_githubChannelRotated;
                if ((LinkRefresher == null && !canRotate) || refreshed >= maxRefreshes)
                    break;
                // 【2026-12-10 修·UC 大文件尾部断崖】_forceLinkRefresh 是慢读分支置位的"必须换链"标志：
                // 这条链已把某个大剩余片拖到 13 B/s，重试同一链大概率还是同一个慢节点，必须换链。
                // 不另造计数器 —— 换链配额照常走 refreshed++ / maxRefreshes，达上限自然 break。
                if (!IsSignatureExpired(msg) && !tailStall && !canRotate && !_forceLinkRefresh)
                    break;

                // GitHub 无回调：优先走内置通道轮换。
                if (LinkRefresher == null && canRotate)
                {
                    string rotated = RotateGitHubChannel(url);
                    if (rotated == null) break;
                    url = rotated;
                    refreshed++;
                    Log?.Invoke("已轮换 GitHub 下载通道，从断点继续（分片不重下）。");
                    continue;
                }

                if (tailStall)
                {
                    Log?.Invoke(string.Format(
                        "收尾阶段停滞（只剩 {0} 片），正在换一条新直链以避开慢节点 —— "
                        + "重试同一链接大概率还是同一个节点。",
                        _lastRemainParts));
                    // 换链后重置，避免下一轮把普通失败也当成尾部停滞
                    _lastRemainParts = 0;
                }
                // 【2026-12-10】进入换链流程即清零强制换链标志，
                // 防止下一轮（若新链又慢）把旧标志当成"必须换"而跳过配额判断；
                // 新一轮若真又慢，慢读分支会重新置位。
                _forceLinkRefresh = false;

                cancel.ThrowIfCancellationRequested();

                // 【2026-10-25 新增】先看预取任务有没有已经取好一条更热的链。
                //
                // 预取成功时会把新链写进 _prefetchedUrl。如果它跟当前 url 不同，
                // 直接用它 —— 省掉一次取链接口调用（预取刚取的，还在有效期内）。
                // 这样"预取 + 撞 403 兜底"两条路能协同，而不是各取各的。
                //
                // ⚠️ 放在 refreshed++ **之前**：复用现成的链并没有调接口，
                //    不该消耗刷新配额（否则大文件会因"预取 + 兜底"双计而提前耗尽）。
                string prefetched = _prefetchedUrl;
                if (!string.IsNullOrEmpty(prefetched)
                    && !string.Equals(prefetched, url, StringComparison.Ordinal))
                {
                    Log?.Invoke("直链已失效，但后台已提前取好一条新链，直接换用（省一次取链请求）。");
                    url = prefetched;
                    _prefetchedUrl = null;
                    Log?.Invoke("已换用新直链，继续下载。");
                    continue;
                }

                refreshed++;
                Log?.Invoke(string.Format(
                    "直链已失效（{0}），正在重新获取第 {1}/{2} 次…已下载的部分会保留，换新链后自动续传。",
                    Trim(msg, 60), refreshed, maxRefreshes));

                string fresh = null;
                try
                {
                    fresh = await LinkRefresher(cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log?.Invoke("重新获取直链失败: " + ex.Message);
                }

                if (string.IsNullOrEmpty(fresh) || string.Equals(fresh, url, StringComparison.Ordinal))
                {
                    Log?.Invoke("未能取到新的直链（接口未返回或与旧链相同），本次任务中止，断点已保留。");
                    break;
                }

                url = fresh;
                Log?.Invoke("已换用新直链，继续下载。");
            }

            // 4xx（尤其 412）通常是防盗链/签名校验失败：换更干净的请求头，单线程全量 GET 兜底重试。
            //
            // ⚠️ 但**只有磁盘上确实一点进度都没有**时才能这么做：
            // ClearPartial 会把目标文件、.qmeta 和分片目录一并删掉。
            // 若已经下了几个小时再走这条路，用户就从零重来 —— 宁可失败并保留断点，
            // 也不要静默毁掉进度。这条以前是无条件执行的，属于真实缺陷。
            if (!IsRetryable4xx(msg))
                return new DownloadResult { Ok = false, Message = msg };

            if (HasProgress(dest))
            {
                return new DownloadResult
                {
                    Ok = false,
                    // 【2026-10-20】免转存任务现在**会自动重新解析分享**（stoken 过期自愈）：
                    // 上层通过 LinkRefresher 回调 → MainWindow.GetShareLinkWithReResolveAsync
                    // 重新申请 stoken、逐级下钻找回文件、拿新 share_fid_token，再续上。
                    // 只有连"重新解析"都失败（分享被取消/删除/改密码）才需要用户手动处理。
                    Message = msg + (ResumeCannotRefresh
                        ? "（已保留断点与已下载部分。这是「免转存下载」：若分享凭证已过期，"
                          + "程序会尝试自动重新解析分享并续传；若分享已被取消、删除或改了提取码，"
                          + "则需要重新解析分享后再下。）"
                        : "（已保留断点与已下载部分，重新获取直链后可续传）"),
                };
            }

            int i = 0;
            foreach (var fb in FallbackHeaders())
            {
                i++;
                cancel.ThrowIfCancellationRequested();
                ClearPartial(dest);
                var (ok2, msg2) = await DownloadSingleAsync(url, dest, fb, null, progress, cancel, pause).ConfigureAwait(false);
                if (ok2)
                    return new DownloadResult { Ok = true };
                msg = msg + "; 兜底" + i + "(" + msg2 + ")";
            }
            return new DownloadResult { Ok = false, Message = msg };
        }

        // ==================== 【2026-12-13/14】完整性校验失败后的"保分片修复重试" ====================

        /// <summary>
        /// 本次 DownloadAsync 周期内是否已尝试过一次保分片修复重试（防校验失败→重试→再失败死循环）。
        /// 与 _prefetchedUrl 一样在 DownloadAsync 入口清零（实例可能被多任务复用）。
        /// </summary>
        private bool _redownloadAttempted;

        // ==================== 【2026-12-14】日志节流（用户反馈"重换链接刷屏"） ====================
        // 这些计数在每个 DownloadAsync 入口清零（实例可能被多任务复用）。
        /// <summary>全局慢连接重连次数（首条详细日志 + 每 10 条一条汇总）。</summary>
        private int _slowReconnectLogCount;
        private long _slowReconnectLastSummaryMs;
        /// <summary>已打过"接受慢连接"日志的片号（每片只打一次）。</summary>
        private readonly HashSet<int> _slowAcceptedLoggedParts = new HashSet<int>();
        /// <summary>互助日志节流：每 5 秒最多一条（互助可能每秒触发多次）。</summary>
        private long _helpLogLastMs;

        // ==================== 【2026-12-14】账本校准（两套账本：done vs mergedTotal） ====================

        /// <summary>
        /// 用**目标文件真实长度**校正分片账本 W（契约 §5②）。
        /// <para>背景：进度条 done=ΣW 是"分片写入账本"，目标文件长度是"合并账本"，
        /// 两者独立。让片收缩/重复写等路径把 W 灌到 372MB，而合并线程因 pick&lt;0 等
        /// 只写出 71MB；虚高的 W 让重试以为没缺口，死循环。</para>
        /// <para>本方法只改 <see cref="PartPlan.W"/> 并 SavePlan —— **绝不删任何分片文件**。
        /// 区间完全落在 [0, have) 的片保留满 W（已真合并）；覆盖 have 的头部片 W 只认
        /// 已合并部分（have-S）；更后面的片按分片文件磁盘真实长度保留（缺口留给重下）。</para>
        /// <returns>校正后实际已合并字节数（≈ have）。</returns>
        /// </summary>
        private long ReconcilePartsAgainstTarget(string dest, DownloadPlan plan,
            long have, string metaPath, string partsDir)
        {
            long reconciled = 0;
            try
            {
                if (plan == null || plan.Parts == null) return have;
                if (have < 0) have = 0;
                if (plan.Total > 0 && have > plan.Total) have = plan.Total;

                for (int i = 0; i < plan.Parts.Count; i++)
                {
                    var p = plan.Parts[i];
                    long sz = p.E - p.S + 1;
                    if (sz <= 0) continue;

                    if (p.E < have)
                    {
                        // 区间完全落在已合并前缀内（E <= have-1）：真已合并，W 保持满。
                        p.W = sz;
                        reconciled += sz;
                        continue;
                    }
                    if (p.S <= have && have <= p.E)
                    {
                        // 覆盖 have 的头部片：只承认已合并的那一段，多写的视为待补。
                        p.W = have - p.S;
                        if (p.W < 0) p.W = 0;
                        if (p.W > sz) p.W = sz;
                        reconciled += p.W;
                        continue;
                    }
                    // 完全在 have 之后：按分片文件磁盘真实长度保留（不删除、不补满）。
                    long diskLen = 0;
                    try
                    {
                        var fi = new FileInfo(PartPath(partsDir, i));
                        if (fi.Exists) diskLen = fi.Length;
                    }
                    catch { }
                    if (diskLen > sz) diskLen = sz;
                    p.W = diskLen;
                }
                SavePlan(metaPath, plan);
                Log?.Invoke(string.Format(
                    "[账本校准] 目标文件真实 {0}，已把分片 W 校正为真实合并量（未删除任何分片）。",
                    Fmt(have)));
            }
            catch (Exception ex)
            {
                Log?.Invoke("[账本校准] 校正失败（已跳过）: " + ex.Message);
                return have;
            }
            return reconciled > 0 ? reconciled : have;
        }

        /// <summary>
        /// 收尾三方对账（gopeed 契约 §6 建议2）：
        /// ① finalLen=目标文件磁盘长度 ② mergedBytes=合并线程已搬字节 ③ Σpart.W=分片实际写盘字节。
        /// 三者任一与 total 不符即未完成，打差值日志区分"没下完"vs"没合并完"：
        /// <list type="bullet">
        /// <item>分片数据够（ΣW≈total）但目标文件短 → **没合并完**：重跑合并排空（不删片、不重下）；</item>
        /// <item>分片数据也不够（ΣW&lt;total）→ **没下完**：校准账本 + 保分片续传补缺口。</item>
        /// </list>
        /// </summary>
        private async Task<(bool ok, string msg)> ReconcileAndResumeAsync(string url, string dest,
            long total, long mergedBytes, Dictionary<string, string> headers,
            IProgress<DownloadProgress> progress, string metaPath, string partsDir,
            CancellationToken cancel, PauseToken pause)
        {
            long finalLen = 0;
            try { finalLen = new FileInfo(dest).Length; } catch { }
            DownloadPlan plan = null;
            try { plan = LoadPlan(metaPath); } catch { }
            long sumW = 0;
            if (plan != null && plan.Parts != null)
                foreach (var p in plan.Parts)
                    sumW += p.W > 0 ? p.W : 0;

            Log?.Invoke(string.Format(
                "[三方对账] 目标={0} 合并线程={1} 分片账本={2} 期望={3}（差值：合并 {4}，分片 {5}）",
                Fmt(finalLen), Fmt(mergedBytes), Fmt(sumW), Fmt(total),
                Fmt(total - mergedBytes), Fmt(total - sumW)));

            // ---- 情况 A：分片数据够但目标文件短 → 合并没搬完 → 就地重跑合并排空 ----
            if (sumW >= total - 1024 && finalLen < total)
            {
                Log?.Invoke("[三方对账] 分片数据齐全，属于「合并没搬完」：重跑合并排空（不删任何分片）。");
                long moved = await RunMergeDrainAsync(dest, total, plan, partsDir, cancel).ConfigureAwait(false);
                long after = 0;
                try { after = new FileInfo(dest).Length; } catch { }
                if (after == total)
                {
                    Log?.Invoke("[三方对账] 合并排空完成，目标文件已到 " + Fmt(total) + "。");
                    return (true, "");
                }
                // 排空仍未补齐（分片文件可能真缺数据）：校准账本后按"没下完"处理。
                Log?.Invoke(string.Format("[三方对账] 合并排空后仍差 {0}，按「没下完」续传补缺口。", Fmt(total - after)));
            }

            // ---- 情况 B：分片本身没下全 → 校准账本 + 保分片续传 ----
            long reconciled = ReconcilePartsAgainstTarget(dest, plan, finalLen, metaPath, partsDir);
            Report(progress, reconciled, total, 0, "正在补下缺口");
            return await RedownloadWholeAsync(url, dest, total, headers, progress, cancel, pause)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// 重跑合并排空：按区间覆盖（S&lt;=target&lt;=E，同 :4020-4024）定位，
        /// 把每个分片尚未合并进目标文件的部分 append 上去。绝不删分片文件。
        /// <returns>本次实际 append 的字节数。</returns>
        /// </summary>
        private async Task<long> RunMergeDrainAsync(string dest, long total, DownloadPlan plan,
            string partsDir, CancellationToken cancel)
        {
            long moved = 0;
            if (plan == null || plan.Parts == null) return moved;
            try
            {
                using (var mfs = new FileStream(dest, FileMode.Append, FileAccess.Write,
                           FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan))
                {
                    var buf = new byte[1024 * 1024];
                    // 循环直到一轮没有任何 append（分片文件可能还没最终 flush）。
                    for (int pass = 0; pass < 8; pass++)
                    {
                        long round = 0;
                        cancel.ThrowIfCancellationRequested();
                        long target = mfs.Length;
                        if (target >= total) break;

                        for (int i = 0; i < plan.Parts.Count; i++)
                        {
                            var p = plan.Parts[i];
                            long sz = p.E - p.S + 1;
                            if (sz <= 0 || p.E < target) continue;  // 完全在已合并前缀内
                            long inPart = target >= p.S ? target - p.S : 0;
                            if (inPart >= sz) continue;

                            string pp = PartPath(partsDir, i);
                            long onDisk = 0;
                            try { var fi = new FileInfo(pp); if (fi.Exists) onDisk = Math.Min(fi.Length, sz); }
                            catch { }
                            if (onDisk <= inPart) continue;

                            using (var pfs = new FileStream(pp, FileMode.Open, FileAccess.Read,
                                       FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan))
                            {
                                pfs.Seek(inPart, SeekOrigin.Begin);
                                long pending = onDisk - inPart;
                                while (pending > 0)
                                {
                                    int want = (int)Math.Min(buf.Length, pending);
                                    int n = await pfs.ReadAsync(buf, 0, want).ConfigureAwait(false);
                                    if (n <= 0) break;
                                    await mfs.WriteAsync(buf, 0, n).ConfigureAwait(false);
                                    pending -= n; round += n; moved += n;
                                    target += n;
                                    if (target >= total) break;
                                }
                            }
                            if (target >= total) break;
                        }
                        await mfs.FlushAsync().ConfigureAwait(false);
                        if (round <= 0) break;   // 没有新数据可搬，停止
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log?.Invoke("[三方对账] 合并排空出错: " + ex.Message);
            }
            return moved;
        }

        /// <summary>
        /// 对"长度已到位"的文件做一次收尾内容校验（防线二/三/四）。
        /// 返回 null = 校验被关闭或校验器自身故障（调用方按放行处理，绝不因校验器出错弄坏下载）。
        /// </summary>
        private async Task<IntegrityChecker.FinalVerdict> VerifyCompleteAsync(
            string dest, long total, CancellationToken cancel)
        {
            if (IntegrityChecker.Level == IntegrityChecker.VerifyLevel.Off) return null;
            try
            {
                return await IntegrityChecker.VerifyFinalFileAsync(
                    dest, total, IntegrityChecker.Level, m => Log?.Invoke(m), cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log?.Invoke("[完整性] 校验过程出错（已跳过，不影响下载结果）: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 内容校验失败后的自愈（2026-12-14 架构纠正）。
        ///
        /// 🚨🚨【核心红线】绝不删目标文件 / .qmeta / 分片目录！
        /// 用户明确要求：「之前那个失败任务 你的目标 就是可以继续续传尾部 … 不然之前的都白下了，浪费流量」。
        /// 221MB 的分片（p000xxx×43）一旦 ClearPartial 就全白下——这是绝对禁止的。
        ///
        /// 现在的做法：**保留全部分片与目标文件**，只轮换一次下载通道（GitHub 镜像↔原始直链，
        /// 见 _githubChannels），然后重新走一次 AttemptAsync —— 它会读回 .qmeta 的已有分片进度，
        /// 只补下未完成的部分（尾部），不重下已完成的 221MB。
        ///
        /// 每任务只允许一次这样的修复重试（_redownloadAttempted），第二次失败直接报错交还用户。
        /// </summary>
        private async Task<(bool ok, string msg)> RedownloadWholeAsync(string url, string dest,
            long expectedTotal, Dictionary<string, string> headers, IProgress<DownloadProgress> progress,
            CancellationToken cancel, PauseToken pause)
        {
            if (_redownloadAttempted)
                return (false, "内容校验仍未通过（已尝试一次保分片修复重试）。已完成的分片与进度均已保留，"
                    + "可直接点重试继续补下尾部；若反复出现请更换下载源。");
            _redownloadAttempted = true;

            // 🚨 不调 ClearPartial！目标文件、.qmeta、分片目录原样保留。
            string retryUrl = RotateGitHubChannel(url);
            Log?.Invoke(retryUrl != null
                ? "[完整性] 校验未通过：保留全部分片与进度，切换到备用通道后继续补下尾部…"
                : "[完整性] 校验未通过：保留全部分片与进度，按原通道重新补下尾部…");
            try
            {
                // 重新走 AttemptAsync：读回 .qmeta 已有进度，只下未完成的分片。
                var (ok, msg) = await AttemptAsync(retryUrl ?? url, dest, headers, progress, cancel, pause, DateTime.UtcNow)
                    .ConfigureAwait(false);
                if (!ok) return (false, msg);

                long fixedLen = 0;
                try { fixedLen = new FileInfo(dest).Length; } catch { }
                if (expectedTotal > 0 && fixedLen != expectedTotal)
                {
                    return (false, string.Format("修复重试后大小不符：期望 {0}，实际 {1}（分片已保留，可继续重试）。",
                        expectedTotal, fixedLen));
                }
                Log?.Invoke("[完整性] 保分片修复重试完成且校验通过。");
                return (true, "");
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消");
            }
            catch (Exception ex)
            {
                return (false, ex.GetType().Name + ": " + ex.Message + "（分片已保留，可继续重试）");
            }
        }

        /// <summary>是否是"直链签名/授权已过期"这类错误（重新取链有意义）。</summary>
        private static bool IsSignatureExpired(string err)
        {
            var m = Regex.Match(err ?? "", @"HTTP (\d+)");
            if (!m.Success)
                return false;
            int code;
            if (!int.TryParse(m.Groups[1].Value, out code))
                return false;
            // 401 未授权、403 签名过期/防盗链、412 前置条件失败（夸克常用它表示签名校验不过）
            return code == 401 || code == 403 || code == 412;
        }

        /// <summary>
        /// 磁盘上是否已有"实际下载进度"。判据是 .qmeta 里有没有分片记过已写字节，
        /// **不能看目标文件大小** —— 共写模式会预分配成满尺寸，那个长度不代表下了多少。
        /// </summary>
        private bool HasProgress(string dest)
        {
            try
            {
                string pd, mp;
                ResolvePaths(dest, out pd, out mp);
                var plan = LoadPlan(mp);
                if (plan?.Parts != null)
                {
                    foreach (var p in plan.Parts)
                    {
                        if (p.W > 0)
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        private async Task<(bool ok, string msg)> AttemptAsync(string url, string dest,
            Dictionary<string, string> headers, IProgress<DownloadProgress> progress,
            CancellationToken cancel, PauseToken pause, DateTime taskStart)
        {
            var (total, supports) = await ProbeAsync(url, headers, cancel).ConfigureAwait(false);
            // 记下探测到的总大小：主循环据此动态决定"允许刷新几次直链"
            // （大文件要下几小时，直链 TTL 只有 5~10 分钟，固定 5 次会不够）。
            if (total > 0) _lastProbedTotal = total;
            if (supports && total > 0)
            {
                // 落盘方式（直写 / 独立分片+边合并）由 _writeMode 决定，
                // 在 DownloadSegmentedAsync 内部统一分派，这里不再分支。
                return await DownloadSegmentedAsync(url, dest, headers, total, progress, cancel, pause, taskStart).ConfigureAwait(false);
            }
            return await DownloadSingleAsync(url, dest, headers, total, progress, cancel, pause).ConfigureAwait(false);
        }

        private Dictionary<string, string> BuildHeaders()
        {
            // 【网盘抽象 P0】基线头全部来自 DownloadContext，不再硬编码夸克。
            // 这让 UC 的 Origin=drive.uc.cn / Referer=drive.uc.cn/ 能正确发出去。
            var h = _ctx.BuildBaseHeaders();

            // 显式下发完整 Cookie，与 Python 版 _headers() 行为一致。
            // 只靠 CookieContainer 隐式附加并不可靠：它按域/路径过滤，
            // 而直链域名（如 dl-pc-zb.drive.quark.cn / UC 的 OSS 域）与种入时使用的
            // 种子域未必总能匹配上。实测 Python 版不带 Cookie 会被防盗链直接拒（412）。
            if (!string.IsNullOrEmpty(_cookie))
                h["Cookie"] = _cookie;

            // 客户端伪装补齐：取链时用的是"客户端"身份（ApiUa），
            // 下载时若只带 UA 不带 Origin/Sec-Fetch，头集合就不自洽 ——
            // 真实客户端发起请求时这组头是齐的，缺项本身即异常特征。
            // ⚠️ 这里只补**通用**的，覆盖型（Origin 等）已经由 ctx 给过了，
            //    不要再用常量盖回去，否则等于把 P0 的修复又抹掉。
            if (!h.ContainsKey("Accept")) h["Accept"] = "*/*";
            if (!h.ContainsKey("Accept-Language")) h["Accept-Language"] = "zh-CN,zh;q=0.9,en;q=0.8";
            if (!h.ContainsKey("Sec-Fetch-Dest")) h["Sec-Fetch-Dest"] = "empty";
            if (!h.ContainsKey("Sec-Fetch-Mode")) h["Sec-Fetch-Mode"] = "cors";
            if (!h.ContainsKey("Sec-Fetch-Site")) h["Sec-Fetch-Site"] = "cross-site";
            return h;
        }

        /// <summary>
        /// 把 Cookie 串种进 CookieContainer。
        /// <para>★ 域必须来自 <see cref="DownloadContext.CookieSeedDomain"/> —— 写死
        /// <c>.quark.cn</c> 会让 UC 的 Cookie 全部落进夸克域，请求时一个都不附带。</para>
        /// </summary>
        private void SeedCookies(CookieContainer jar, string cookie)
        {
            if (string.IsNullOrEmpty(cookie))
                return;
            string domain = !string.IsNullOrEmpty(_ctx.CookieSeedDomain)
                ? _ctx.CookieSeedDomain
                : ".quark.cn";
            foreach (var part in cookie.Split(';'))
            {
                var p = part.Trim();
                if (p.Length == 0)
                    continue;
                int eq = p.IndexOf('=');
                if (eq <= 0)
                    continue;
                try
                {
                    jar.Add(new Cookie(p.Substring(0, eq).Trim(), p.Substring(eq + 1).Trim(), "/", domain));
                }
                catch
                {
                    // 单个 Cookie 异常不影响整体
                }
            }
        }

        /// <summary>
        /// 主请求失败后的降级头序列（CDN 对缺项的容忍度各不相同）。
        /// <para>同样改为跟随上下文：UA/Referer/Origin 都取 <see cref="_ctx"/>，
        /// 否则 UC 走到降级路径时又会变回夸克身份。</para>
        /// </summary>
        private IEnumerable<Dictionary<string, string>> FallbackHeaders()
        {
            string ua = _ua ?? QuarkConstants.DlUa;
            string referer = _referer ?? QuarkConstants.Referer;
            string origin = !string.IsNullOrEmpty(_ctx.Origin) ? _ctx.Origin : QuarkConstants.Origin;

            yield return new Dictionary<string, string>
            {
                { "User-Agent", ua },
                { "Referer", referer },
                { "Origin", origin },
            };
            yield return new Dictionary<string, string>
            {
                { "User-Agent", ua },
            };
        }

        private static bool IsRetryable4xx(string err)
        {
            var m = Regex.Match(err ?? "", @"HTTP Error (\d+)");
            if (!m.Success)
                m = Regex.Match(err ?? "", @"HTTP (\d+)");
            if (!m.Success)
                return false;
            int code;
            return int.TryParse(m.Groups[1].Value, out code) && code >= 400 && code < 500;
        }

        private void ClearPartial(string dest)
        {
            string pd, mp;
            ResolvePaths(dest, out pd, out mp);
            try { File.Delete(mp); } catch { }
            // 独立分片模式会留下一个分片目录。不清理的话，用户取消一次就在
            // 下载目录里永久留一堆孤儿文件 —— 尤其是大文件，分片加起来可能好几 GB。
            try
            {
                if (Directory.Exists(pd))
                    Directory.Delete(pd, true);
            }
            catch { }
            // 指定了 partsRoot 时，分片目录的**父目录**（hash 目录）也是我们建的，
            // 一并清掉，否则会在根目录下堆积一堆空壳子目录。
            if (!string.IsNullOrEmpty(_partsRoot))
            {
                try
                {
                    string baseDir = Path.GetDirectoryName(pd);
                    if (!string.IsNullOrEmpty(baseDir) && Directory.Exists(baseDir)
                        && Directory.GetFileSystemEntries(baseDir).Length == 0)
                        Directory.Delete(baseDir, false);
                }
                catch { }
            }
            try { if (File.Exists(dest)) File.Delete(dest); } catch { }
        }

        // ---------------- 探测 ----------------

        private async Task<(long total, bool supports)> ProbeAsync(string url, Dictionary<string, string> headers,
            CancellationToken cancel)
        {
            try
            {
                var h = new Dictionary<string, string>(headers) { ["Range"] = "bytes=0-0" };
                using (var req = BuildRequest(HttpMethod.Get, url, h))
                using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
                {
                    // 【2026-10-22 诊断】用户反馈"取链成功但速度一直是 0"，
                    // 需要看清楚探测阶段服务端到底回了什么 —— 尤其是 412/403 时
                    // 响应体里那句 reason（Tengine 的 412 只说 precondition failed，
                    // 而夸克业务层的 JSON 会带 code/message，差别很大）。
                    int probeCode = (int)resp.StatusCode;
                    if (probeCode != 200 && probeCode != 206)
                    {
                        string body = "";
                        try
                        {
                            body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false) ?? "";
                        }
                        catch { }
                        // 【2026-10-23 精简】只保留判断"谁挡的"所需的两项：
                        //   · Server（Tengine = 请求层拦截；OSS = 业务层拒绝）
                        //   · body（OSS 会带 <Code>，Tengine 只有一行 HTML）
                        // 其余响应头（Access-Control-*、Timing-Allow-Origin 等）
                        // 对定位没有帮助，全打出来只是刷屏。
                        string server = "-";
                        try { server = resp.Headers.Server != null ? resp.Headers.Server.ToString() : "-"; }
                        catch { }

                        Log?.Invoke("[诊断·探测] 直链探测 HTTP " + probeCode + " "
                            + (resp.ReasonPhrase ?? "")
                            + "｜host=" + SafeHost(url)
                            + (SafeHost(url).IndexOf("guest", StringComparison.OrdinalIgnoreCase) >= 0
                                ? "｜⚠ 游客域名" : "")
                            + "｜Server=" + Trim(server, 40)
                            + "｜body=" + Trim(body.Replace("\r", " ").Replace("\n", " "), 300));
                    }
                    else
                    {
                        // 探测成功也记一行：这样"哪种域名能下"就有正面证据，
                        // 而不是只靠失败日志反推。
                        Log?.Invoke("[诊断·探测] 直链可用 HTTP " + probeCode
                            + "｜host=" + SafeHost(url)
                            + "｜Content-Range=" + (resp.Content.Headers.ContentRange == null
                                ? "-" : resp.Content.Headers.ContentRange.ToString()));
                    }

                    if (probeCode == 206)
                    {
                        var cr = resp.Content.Headers.ContentRange;
                        if (cr != null && cr.Length.HasValue)
                            return (cr.Length.Value, true);
                    }
                    long cl = resp.Content.Headers.ContentLength ?? -1;
                    if (cl > 0)
                        return (cl, false);
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke("[诊断·探测] 异常 " + ex.GetType().Name + ": " + ex.Message
                    + "｜host=" + SafeHost(url));
            }
            return (-1, false);
        }

        /// <summary>从直链里取 host（诊断日志用；直链本身很长，不能整条打出来）。</summary>
        private static string SafeHost(string url)
        {
            try { return new Uri(url).Host; }
            catch { return "?"; }
        }

        private HttpRequestMessage BuildRequest(HttpMethod method, string url, Dictionary<string, string> headers)
        {
            var req = new HttpRequestMessage(method, url);
            foreach (var kv in headers)
            {
                if (kv.Key.Equals("Range", StringComparison.OrdinalIgnoreCase))
                {
                    // Range 必须走类型化属性：字符串方式在 .NET Framework 上可能不生效
                    req.Headers.Range = System.Net.Http.Headers.RangeHeaderValue.Parse(kv.Value);
                }
                else
                {
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
            return req;
        }

        // ---------------- 单线程下载 ----------------

        private async Task<(bool ok, string msg)> DownloadSingleAsync(string url, string dest,
            Dictionary<string, string> headers, long? total, IProgress<DownloadProgress> progress,
            CancellationToken cancel, PauseToken pause)
        {
            long existing = 0;
            try
            {
                if (File.Exists(dest))
                    existing = new FileInfo(dest).Length;
            }
            catch { }

            // 【关键防御】不要相信"文件长度 == 已下载进度"。
            // SharedFile 模式会把目标文件预分配成满尺寸（SetLength(total)），
            // 此时文件长度 == total，但里面可能一个字节都没下。
            // 若此时走单线程兜底（分片阶段失败后），原代码会用 FileMode.Append
            // 从这个"满尺寸空洞文件"的末尾继续写，结果是最终大小变成 2×total，
            // 文件彻底损坏，而用户看到的提示只是"兜底重试"。
            //
            // 判据：长度已经 >= 总大小 → 说明这是预分配的空洞文件（或已下完），
            // 单线程从 0 重下，用 Create 覆盖，绝不 Append。
            bool preallocated = total.HasValue && total.Value > 0 && existing >= total.Value;
            if (preallocated)
                existing = 0;

            try
            {
                var h = new Dictionary<string, string>(headers);
                if (existing > 0)
                    h["Range"] = "bytes=" + existing + "-";

                using (var req = BuildRequest(HttpMethod.Get, url, h))
                using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
                {
                    bool resume = existing > 0 && (int)resp.StatusCode == 206;
                    if (existing > 0 && (int)resp.StatusCode != 206)
                    {
                        // 服务器忽略 Range → 重发不带 Range，从头重下
                        resp.Dispose();
                        req.Dispose();
                        return await ReadSingleBodyAsync(url, headers, dest, 0, total, progress, cancel, pause).ConfigureAwait(false);
                    }
                    return await ReadSingleBodyFromResponseAsync(resp, dest, resume ? existing : 0, total, progress, cancel, pause).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消");
            }
            catch (Exception ex)
            {
                return (false, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private async Task<(bool ok, string msg)> ReadSingleBodyAsync(string url, Dictionary<string, string> headers,
            string dest, long initialDone, long? total, IProgress<DownloadProgress> progress,
            CancellationToken cancel, PauseToken pause)
        {
            using (var req = BuildRequest(HttpMethod.Get, url, headers))
            using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
            {
                return await ReadSingleBodyFromResponseAsync(resp, dest, initialDone, total, progress, cancel, pause).ConfigureAwait(false);
            }
        }

        private async Task<(bool ok, string msg)> ReadSingleBodyFromResponseAsync(HttpResponseMessage resp, string dest,
            long initialDone, long? total, IProgress<DownloadProgress> progress, CancellationToken cancel, PauseToken pause)
        {
            long done = initialDone;
            // 速度显示统一走 EWMA，与分片路径用同一套算法 ——
            // 否则单线程兜底路径和分片路径的读数风格会不一致。
            var meter = new SpeedMeter(SpeedTauSec, done, DateTime.UtcNow);
            int code = (int)resp.StatusCode;
            if (code != 200 && code != 206)
                return (false, "HTTP " + code + " " + resp.ReasonPhrase);
            try
            {
                using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                // 用显式 Seek 而不是 FileMode.Append：
                // Append 的语义是"永远追加到当前末尾"，一旦 initialDone 与实际文件长度
                // 不一致（预分配、上次缓冲未落盘等），就会把数据写到错误位置且无法察觉。
                // 改为 OpenOrCreate + Seek(initialDone) 后，写位置由我们显式决定，
                // 与进度记账严格一致。
                // ⚠️ FileShare 必须带 **Delete**：用户点「删除本地文件」/「取消」时，
                //    只要还有一个句柄没声明 FILE_SHARE_DELETE，Windows 就会拒绝删除
                //    （报"文件正被另一进程使用"）—— 那正是"分片/半成品删不干净"的根因。
                //    带上 Delete 后，文件可以随时被删/改名，我们这边的写入照旧（写到已删除的文件上）。
                using (var fs = new FileStream(dest, FileMode.OpenOrCreate,
                           FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, QuarkConstants.DownloadChunk))
                {
                    if (initialDone > 0)
                    {
                        if (fs.Length > initialDone)
                            fs.SetLength(initialDone);     // 截掉预分配/残留的尾部
                        fs.Seek(initialDone, SeekOrigin.Begin);
                    }
                    else
                    {
                        fs.SetLength(0);                   // 从头下：清空任何残留
                        fs.Seek(0, SeekOrigin.Begin);
                    }

                    var buf = new byte[QuarkConstants.DownloadChunk];
                    var lastReport = DateTime.UtcNow;
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (pause != null)
                            await pause.WaitIfPausedAsync(cancel).ConfigureAwait(false);
                        int n = await stream.ReadAsync(buf, 0, buf.Length, cancel).ConfigureAwait(false);
                        if (n <= 0)
                            break;
                        // 【2026-10-20 移植】写盘前再查一次暂停：net48 内容流读取不响应取消令牌，
                        // 暂停那刻在途的读会带数据正常返回；不拦就会继续写盘、进度继续涨。
                        if (pause != null)
                            await pause.WaitIfPausedAsync(cancel).ConfigureAwait(false);
                        await fs.WriteAsync(buf, 0, n, cancel).ConfigureAwait(false);
                        done += n;
                        // 节流：单线程路径按 200ms 报一次进度，避免高速下载时 UI 被刷爆
                        var now = DateTime.UtcNow;
                        if ((now - lastReport).TotalMilliseconds >= 200)
                        {
                            Report(progress, done, total, meter.Sample(done, now));
                            lastReport = now;
                        }
                    }
                }
                Report(progress, done, total, 0);
                return (true, "");
            }
            catch (OperationCanceledException)
            {
                return (false, "已取消");
            }
            catch (Exception ex)
            {
                return (false, ex.GetType().Name + ": " + ex.Message);
            }
        }

        // ---------------- 分片下载（直写，无合并） ----------------

        /// <summary>
        /// 把文件切成若干区间，供多 worker 以"工作窃取"方式领取。
        ///
        /// 设计目标：**让不同大小的文件都能跑出它带宽上限的速度**，
        /// 而且读数要稳、不要忽高忽低。
        ///
        /// 历史教训（两次，方向相反）：
        ///  1. 早先单分片下限硬编码 4MB，30MB 的文件只能切 7 片，
        ///     用户把线程数调到 512 也只用上 7 个连接 —— 设置形同虚设。
        ///  2. 后来改成"片大小 = 总大小 / 线程数"，用户填 512 就切 512 片。
        ///     结果虽然快，但**速度剧烈波动**：分片太碎，每个连接要换好几次片，
        ///     而每换一次都要重新建连（TCP+TLS 握手期间那条槽位零吞吐），
        ///     于是速度在"满速"和"换片空窗"之间来回锯齿。
        ///
        /// **【第二轮修正】上面那套"片数尽量少"的思路是错的。**
        /// 教训来自 Python 版对比实测：同样的网络、账号、文件，
        /// Python 版能跑 20~100+ MB/s，C# 版只有 3~5 MB/s。
        /// 根因就是分片策略——Python 版「片数 = 线程 × 8，上限 4096」，
        /// C# 版却是「片数 = 并发 × 1.5」，片大而少。
        ///
        /// 为什么"片大而少"会致命：
        ///   夸克 CDN 会按连接限速，总有几条连接明显比别人慢。
        ///   片少时，每条连接领到 1~2 片就没了，一条慢连接攥着一大块
        ///   数据慢慢啃，其它连接早早空闲却无片可抢 —— 这就是「尾部塌缩」，
        ///   整个任务的完成时间被最慢的那条连接拖死，总速度也就塌到几条
        ///   慢连接之和。
        /// 片多时（每线程 8 片），快的连接干完立刻抢下一片，慢的只拖自己，
        /// 负载自动均衡，总速度 ≈ 所有连接的带宽之和。
        ///
        /// 现在的算法（对齐 Python 版）：
        ///   片数 = max(按大小算的基础值, 有效并发 × 8)，夹取到 [1, 4096]
        /// 下限 256KB 保持不变（低于此建连成本占比过高）。
        /// 上限从 256MB 大幅收到 8MB：超过 8MB 的片就开始有"慢连接拖长尾"
        /// 的风险，而 8MB 在百兆链路上也只跑 0.6 秒，不会碎到反复重连。
        ///
        /// 基础值按文件大小分档（借 Python 版 _plan_chunks 的分档思路）：
        /// 小文件不该被开一堆连接去抢几片小数——那样每条连接跑不到一片，
        /// 光握手就把时间耗完了。分档让"片数"随文件大小自然增长。
        /// </summary>
        private static List<(long Start, long End)> Split(long total, int threads)
        {
            if (total <= 0)
                return new List<(long, long)>();

            const int MaxSegments = 16384;              // 上限对齐 Python 版 _FAST_MAX_CHUNKS
            // 🚨 【2026-10-06 4096 → 16384】原来 4096 片、512 并发 = 只有 8× 的储备，
            // 意味着"剩余片数 < 512"时连接数就开始跟着掉 —— 对 9.5GB 文件那是**最后 1.2GB（12%）**，
            // 用户实测「越到后面越慢，最后掉到 0」，日志里是"在飞 2 路"。
            // 提到 16384 后同样文件是 16384 片 × 582KB，掉速窗口缩到最后 300MB（3%），
            // 尾部绝对长度也短得多（最后 1 片只有 582KB 而不是 2.3MB）。
            // ⚠️ 别担心小文件被切碎：下面 bySize 分档仍然生效，片数由 max(bySize, eff×8) 决定，
            //    16384 只是**上限**，只有大文件才够得着。
            // 单分片下限 1MB。
            // 【2026-10-24】原来是 512KB，用户实测 256 并发下 3GB 文件被切成
            // 6097 片 × 0.5MB —— 单连接 2~4KB/s 时下完一片要 2~4 分钟，
            // worker 全部"忙着磨小片"，界面上就是「只有 49 路在传」且总速度几百 KB/s。
            // 片大一点能显著减少 Range 请求次数与切片开销；
            // 尾部塌缩另有「动态窃取」在兜（会把大片切半放回队列），不靠这里切碎。
            const long MinSegBytes = 1L * 1024 * 1024;

            // 文件越大，片可以越大——因为大文件总时长长，单片大一点
            // 也不会显著拖长尾；而小文件必须用小片，否则片数不够分。
            // 8MB 对 3GB 文件是合适的粒度。
            long maxSegBytes;
            if (total < 32L * 1024 * 1024)        maxSegBytes = 1L * 1024 * 1024;   // <32MB → 1MB
            else if (total < 256L * 1024 * 1024)  maxSegBytes = 2L * 1024 * 1024;   // <256MB → 2MB
            else if (total < 2L * 1024 * 1024 * 1024) maxSegBytes = 8L * 1024 * 1024; // <2GB → 8MB
            else                                   maxSegBytes = 16L * 1024 * 1024;  // ≥2GB → 16MB

            // 有效并发：与 SegmentedDownloader.MaxRealConcurrency 保持一致。
            // 用户填得再大，实际也开不出更多连接，切片时就不该按更大的数去切。
            int eff = threads > 0 ? Math.Min(threads, MaxRealConcurrency) : 1;
            if (eff < 1) eff = 1;

            // 片数 = max(按大小算的基础值, 有效并发 × 32)。
            //
            // 🚨 【2026-10-06：8 → 32】"每线程 N 片"正是**尾部掉速窗口的长度**：
            // 剩余片数一旦少于并发数，连接数就跟着掉（剩 2 片 = 只有 2 个连接）。
            // ×8 时窗口 = 4096 片 ≈ 9.5GB 文件的**最后 1.2GB（12%）**，
            // 用户实测「越到后面越慢，最后掉到 0 KB/s」（日志：在飞 2 路、阈值取到下限 12KB/s）。
            // ×32 后窗口缩到 16384 片 ≈ 最后 298MB（3%），单片也从 2.3MB 降到 582KB。
            //
            // ⚠️ 别怕小文件被切碎：下面 seg 会被夹到 [MinSegBytes=512KB, maxSegBytes]，
            //    100MB 文件仍只切出 200 片，不会变成"每条连接跑不到一片"的碎渣。
            // 分档基础值让极小文件不会被切成碎渣。
            // 【2026-11-15】原来的 `bySize` 分档基础值（1/4/16/32/64）与
            // `max(bySize, eff×8)` 一起删除：片数现在直接等于有效并发，
            // 小文件由下面的 capByMinChunk（每片 ≥1MB 的预算）与
            // minSegNow（≥256KB 下限）兜住，不再需要按大小分档。
            // 片数 = max(按大小算的基础值, 有效并发 × 8)，再用两部上限兜住：
            //   ① capByMinChunk —— 保证单片不低于 1MB；
            //   ② MaxSegments  —— 元数据硬上限。
            //
            // 【2026-10-24 关键修复】原来这里是 `eff * 32` 且**没有 capByMinChunk**，
            // 结果 256 并发下 3GB 文件被切成 6097 片 × 0.5MB。
            //
            // 为什么小片会拖慢（用户实测「256 并发只跑出 49 路、总速度几百 KB/s」）：
            //   · 每个 worker 领到一片就必须**下完才领下一片**。单连接只有 2~4 KB/s 时，
            //     下完 0.5MB 要 2~4 分钟 —— 期间它一直"忙着"，但吞吐极低。
            //   · 6000+ 片 × 每片一次 Range 请求 = 建连/握手开销被放大数倍。
            // 原版用 `eff * 8` + capByMinChunk 兜住，宁可片大一点。
            // ==================== 【2026-11-15 学 Gopeed：每连接一块】====================
            // 用户实测要求（原话）：「不是让你移植全部，是让你学会人家的思路 然后移植过来。
            // 现在手机实测 256 线程，人家是一次性就有，然后速度提升也很快」。
            //
            // 【Gopeed 怎么做】internal/protocol/http/fetcher.go 的 splitConnection()：
            //     chunkSize = size / connections
            //     connections[i].Chunk = [chunkSize*i, chunkSize*(i+1)-1]
            // **一次性等分，每个连接拿一整块，一个 HTTP 请求从头流到尾**。
            //
            // 【GeZi 原来怎么做，为什么慢】这里原来是 `wantParts = max(bySize, eff*8)`：
            // 片数 = 连接数的 8 倍（还要被"至少 4× 连接数"兜住）——
            // 4.12GB / 512 连接会切成 4096 片 × 1MB，**每个 worker 要下 8 片**。
            // 两个代价：
            //   ① 每下完一片都要"回领片循环 → 认领 → 发新请求"，8 次空转间隙；
            //   ② ★ 更要命的：1MB 的短请求**刚进入 TCP 拥塞窗口增长期就结束了**，
            //      下一个 Range 请求又从较小的窗口重新爬 —— 连接永远在慢启动里打转，
            //      吞吐自然上不去。Gopeed 的 8MB 长流能让窗口一路涨到链路极限。
            //
            // 【现在怎么改】片数 ≈ 有效并发（每连接一块），单片尽量大（由下面的
            // maxSegBytes 分档与 minSegNow 兜底）。长尾不靠"切碎"来防 ——
            // 靠互助（TryHelpOtherPart 切走别人剩余的一半）与让片（TryYieldTailOfPart），
            // 这两套机制本来就是为"大片攥在少数连接手里"设计的，正好互补。
            long wantParts = eff;
            if (wantParts < 1) wantParts = 1;

            // 片数上限①：单片不低于 MinSegBytes（1MB）。
            //
            // 【2026-11-02 修·UC 尾部掉速】原来这条是硬约束，导致**小文件片数 ≈ 连接数**：
            //   实测 UC 一个 10.71MB 文件、11 路连接 → capByMinChunk=10 片 → 11 条连接抢 10 片，
            //   有 1 条永远空转；更糟的是**没有富余的片可供动态窃取/尾部收缩**，
            //   谁拿到慢片谁就把整个下载拖住 → 用户看到「只剩 1 个连接、7 B/s」。
            //   用户实测反馈：「UC网盘的 又出现 尾部掉速 而且只有一个连接」。
            //
            // 修法：给片数留出**至少 4 倍于连接数**的余量，允许小文件也切细。
            // 代价是每片一次 Range 请求（建连开销），但 4× 连接数是合理折中 ——
            // 片仍然不会碎到"每片几 KB"那种程度。
            long capByMinChunk = total / MinSegBytes;
            if (capByMinChunk < 1) capByMinChunk = 1;

            // 富余片数下限：4 × 连接数（但不超过 512，避免小文件被切出上千片）
            long capByConcurrency = Math.Min(512, (long)eff * 4);
            if (capByConcurrency < 1) capByConcurrency = 1;
            if (capByMinChunk < capByConcurrency) capByMinChunk = capByConcurrency;

            if (wantParts > capByMinChunk) wantParts = capByMinChunk;

            // 片数上限②：元数据硬上限
            if (wantParts > MaxSegments) wantParts = MaxSegments;

            long seg = (total + wantParts - 1) / wantParts;

            // 【2026-11-02 修·UC 尾部掉速】单片下限不能再一律用 MinSegBytes(1MB)。
            //
            // 原来这里 `if (seg < MinSegBytes) seg = MinSegBytes;` 会把上面辛苦算出的
            // "细片"重新拉回 1MB，于是 10.71MB 文件又变回 10 片 —— 富余量全没了。
            // 现在下限跟着"总大小 / 目标片数"走：只要每片仍有 256KB，就允许它比 1MB 小。
            // 256KB 是下载缓冲区大小（QuarkConstants.DownloadChunk），再小就纯是开销了。
            long minSegNow = MinSegBytes;
            if (total / Math.Max(1, capByMinChunk) < minSegNow)
            {
                minSegNow = Math.Max(QuarkConstants.DownloadChunk,
                                      total / Math.Max(1, capByMinChunk));
            }
            if (seg < minSegNow) seg = minSegNow;
            if (seg > maxSegBytes) seg = maxSegBytes;

            // 由上一步的片大小算出片数
            long n = (total + seg - 1) / seg;
            if (n < 1) n = 1;
            if (n > MaxSegments) n = MaxSegments;
            if (n > int.MaxValue) n = int.MaxValue;

            // 重算一次对齐后的片大小（避免因夹取导致最后一片畸形）
            long finalSeg = (total + n - 1) / n;
            if (finalSeg < 1) finalSeg = 1;

            // 收尾保护：若因 MaxSegments 夹取导致单片超过该档上限，
            // 说明文件远超预期（如 100GB+），此时宁可让片大一点，
            // 也不能突破 4096 片的元数据上限。
            var parts = new List<(long Start, long End)>((int)Math.Min(n, int.MaxValue));
            for (long i = 0; i < n; i++)
            {
                long s = i * finalSeg;
                if (s >= total) break;
                long e = Math.Min(s + finalSeg - 1, total - 1);
                parts.Add((s, e));
            }

            // ==================== 头部变长分片（2026-10-14） ====================
            //
            // 【为什么】大文件整片 16MB 时，"开始下载 → 能边看第一段"要等一整片下完。
            // 头部切小片（1MB）可以让播放器**几秒内**就有连续前缀可读。
            //
            // 🚨 实测踩坑（用户 4.97GB 文件，并发 512 档）：
            // 变长分支里 headParts(64) + nMid(4096) = 4160 > maxSegments(4096)
            // → nMid 被夹成 4032 → 若按 4032 重算 midSeg 会更大、被夹回 finalSeg，
            // 但 4032 × 1301609 + 67108864 = 5315594752 够不到 total，
            // 而循环靠 `if (ms >= total) break` 提前退出 → **尾部 15.4MB 被静默丢掉**。
            // ✅ 正解两条：
            //   ① 中后部片大小**直接用 finalSeg**（它对整个 total 是精确的），不按被夹小的 nMid 重算；
            //   ② 用 `while (s < total)` 而不是 `for (nMid)` —— 片数由覆盖关系自然决定。
            const long HeadZoneMinTotal = 1L * 1024 * 1024 * 1024;  // 只在 ≥1GB 的文件启用
            const long HeadZoneBytes = 64L * 1024 * 1024;           // 头部区域最大 64MB
            const long HeadSegBytes = 1L * 1024 * 1024;             // 头部分片 1MB
            const int HeadMaxParts = 64;                            // 头部最多 64 片

            if (total >= HeadZoneMinTotal)
            {
                long headZone = Math.Min(HeadZoneBytes, total / 16);
                long headParts = headZone / HeadSegBytes;
                if (headParts > HeadMaxParts) headParts = HeadMaxParts;
                long headEnd = headParts * HeadSegBytes - 1;
                long remainTotal = total - (headEnd + 1);
                if (headParts >= 2 && remainTotal >= MinSegBytes)
                {
                    long midSeg = finalSeg;   // ← 关键：不按 nMid 重算（见上面踩坑说明）

                    var v = new List<(long Start, long End)>((int)(headParts + n));
                    long s = 0;
                    for (long i = 0; i < headParts; i++)
                    {
                        v.Add((s, s + HeadSegBytes - 1));
                        s += HeadSegBytes;
                    }
                    // 中后部：从 headEnd+1 起按 midSeg 连续切，最后一片吃到 total-1。
                    // 用 while 而不是 for(nMid) —— 片数由覆盖关系自然决定，绝不会丢尾部。
                    while (s < total)
                    {
                        long e = Math.Min(s + midSeg - 1, total - 1);
                        v.Add((s, e));
                        s = e + 1;
                    }
                    return v;
                }
            }

            return parts;
        }

        // ---------------- 分片下载（两种落盘方式共用同一套核心） ----------------
        //
        // SharedFile     —— 多个 worker 直接写目标文件的各自区间。峰值 1×、无合并阶段；
        //                   代价是文件中间存在空洞，未下完时不是有效媒体文件，不能播放。
        // SegmentedFiles —— 每个分片写独立文件，由专用合并线程按序 append 到目标文件
        //                   并立即删除该分片。目标文件从偏移 0 起连续增长，
        //                   因此**可以边下边播**；峰值占用约 1×（目标文件 + 未合并分片），
        //                   而不是 2×（"全部落盘最后再合并"那种做法才是 2×）。
        //
        // 两种方式速度没有实质差别：对照实验（9.1GB / 64 并发）两次都显示
        // 「共写同一文件」与「独立分片」在伯仲之间 —— 瓶颈在夸克 CDN 的单连接限速，
        // 不在写入方式。所以选哪种，取决于要不要边下边播，而不是哪个更快。

        /// <summary>独立分片模式下分片文件的存放目录（与目标文件同级，便于整体清理）。</summary>
        private static string DefaultPartsDir(string dest) => dest + ".qparts";

        /// <summary>
        /// 解析某个目标文件对应的「分片目录」与「续传元数据」路径。
        /// **公开静态**：下载器与界面层（如"删除本地文件"清理分片）必须共用这一份推导，
        /// 否则两处各写一遍，改了 partsRoot 就会漂移 —— 那正是"分片删不掉"的成因。
        ///
        /// 默认（无 partsRoot）：`{dest}.qparts` / `{dest}.qmeta` —— 与目标同级。
        /// 指定 partsRoot：`{root}\{slug}_{fnv8}` 下统一放 `parts/` 与 `meta.json`，
        ///   避免下载目录被一堆 `.qparts` 污染，也支持分片跨盘存放。
        ///
        /// hash 用目标**绝对路径**算（FNV-1a），保证同一文件落到同一目录，
        /// 从而续传能认出旧分片；不同目录下的同名文件也不会互相串。
        /// </summary>
        /// <param name="dest">目标文件完整路径。</param>
        /// <param name="partsRoot">分片根目录；null/空白表示与目标同级。**必须与下载时传入的值一致**。</param>
        public static void ResolvePaths(string dest, string partsRoot, out string partsDir, out string metaPath)
        {
            if (string.IsNullOrWhiteSpace(partsRoot))
            {
                partsDir = DefaultPartsDir(dest);
                metaPath = dest + ".qmeta";
                return;
            }

            string full;
            try { full = Path.GetFullPath(dest); }
            catch { full = dest; }

            string slug = SafeName(Path.GetFileName(dest));
            string key = slug + "_" + Fnv1a(full).ToString("x8");
            string baseDir = Path.Combine(partsRoot.Trim(), key);
            partsDir = Path.Combine(baseDir, "parts");
            metaPath = Path.Combine(baseDir, "meta.json");
        }

        /// <summary>实例内的路径推导：直接复用公开静态实现，保证两边永不漂移。</summary>
        private void ResolvePaths(string dest, out string partsDir, out string metaPath)
            => ResolvePaths(dest, _partsRoot, out partsDir, out metaPath);

        /// <summary>
        /// 计算"删除本地文件"时需要一并清理的分片目录与续传元数据路径。
        ///
        /// 这是给界面层用的<b>只读推导</b>：除了当前 <paramref name="partsRoot"/> 对应的位置，
        /// 还会带上历史遗留的默认位置（`{dest}.qparts` / `{dest}.qmeta`）。
        /// 原因：用户可能**中途改过**分片根目录 —— 之前下载留下的分片在旧位置，
        /// 只按当前位置删就会漏掉，表现为"分片根本没删掉"。
        /// 返回的集合已按路径去重，可直接逐个尝试删除（不存在则跳过）。
        /// </summary>
        public static IEnumerable<string> EnumeratePartialPaths(string dest, string partsRoot)
            => EnumeratePartialPaths(dest, new[] { partsRoot });

        /// <summary>
        /// 同上，但支持传入**多个**分片根目录（当前生效 + 历史用过的）。
        /// 用户多次改过设置时，残留分片可能散落在多个旧根目录下，必须逐个覆盖。
        /// </summary>
        public static IEnumerable<string> EnumeratePartialPaths(string dest, IEnumerable<string> partsRoots)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) 每个（当前 + 历史的）根目录对应的位置
            var roots = new List<string>();
            if (partsRoots != null)
                foreach (var r in partsRoots)
                    if (!string.IsNullOrWhiteSpace(r)) roots.Add(r.Trim());
            if (roots.Count == 0) roots.Add(null);   // 无自定义根 → 只有默认位置

            foreach (var root in roots)
            {
                ResolvePaths(dest, root, out string partsDir, out string metaPath);
                if (seen.Add(partsDir)) yield return partsDir;
                if (seen.Add(metaPath)) yield return metaPath;

                // 指定了 partsRoot 时，hash 目录（分片目录的父目录）也是下载器建的，
                // 删完 parts/meta.json 后它就成了空壳，一并回收，避免堆积。
                if (!string.IsNullOrWhiteSpace(root))
                {
                    string baseDir = Path.GetDirectoryName(partsDir);
                    if (!string.IsNullOrEmpty(baseDir) && seen.Add(baseDir))
                        yield return baseDir;
                }
            }

            // 2) 历史默认位置：即便现在改用了 partsRoot，旧分片也可能留在这里
            string legacyParts = DefaultPartsDir(dest);
            string legacyMeta = dest + ".qmeta";
            if (seen.Add(legacyParts)) yield return legacyParts;
            if (seen.Add(legacyMeta)) yield return legacyMeta;
        }

        /// <summary>把文件名里对路径非法的字符替换掉（分片根目录下要建同名子目录）。</summary>
        private static string SafeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "file";

            // 【2026-11-10 修】先解 HTML 实体，再处理非法字符。
            //
            // 【为什么必须在这里也做一次】API 解析层（QuarkClient/UcClient）已经清洗过新任务，
            // 但**已经存在的任务快照**（state.json 里那些 Name）存的是脏名字 ——
            // 用户实测失败的正是这种：`I&#39;m in the &#39;Stranger Things&#39; world...`。
            // 实体里的 & # ; 全都是 Windows 合法字符，所以下面这层过滤拦不住它们，
            // 于是完整实体原样进入磁盘路径 → 名字凭空长出十几个字符 →
            // 在中文 Windows 的 MAX_PATH 预算里，Directory.CreateDirectory 直接抛异常。
            // 解析层管"新数据"，这里管"老数据 + 任何漏网的路径"，两道都要有。
            string decoded = FileNameSanitizer.DecodeEntities(name);

            var sb = new StringBuilder(decoded.Length);
            foreach (char c in decoded)
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            string s = sb.ToString();
            // 目录名过长会占满 MAX_PATH 预算，截断到 40 字符足够区分。
            return s.Length > 40 ? s.Substring(0, 40) : s;
        }

        /// <summary>FNV-1a 32 位哈希。用于把绝对路径压成一个稳定的短 key（非加密用途）。</summary>
        private static uint Fnv1a(string s)
        {
            uint h = 2166136261;
            foreach (char c in s)
            {
                h ^= c;
                h *= 16777619;
            }
            return h;
        }

        /// <summary>第 idx 片的分片文件路径。定长编号保证按文件名排序即等于按片序。</summary>
        internal static string PartPath(string dir, int idx)
            => Path.Combine(dir, "p" + idx.ToString("D6", CultureInfo.InvariantCulture));

        /// <summary>
        /// 把目录设为隐藏（或取消隐藏）。失败静默 —— 隐藏只是外观，
        /// 权限受限导致设不上时不应影响下载本身。
        /// </summary>
        private static void ApplyHidden(string dir)
        {
            try
            {
                var di = new DirectoryInfo(dir);
                if (!di.Exists)
                    return;
                if (HidePartsDir)
                    di.Attributes |= FileAttributes.Hidden;
                else
                    di.Attributes &= ~FileAttributes.Hidden;
            }
            catch { }
        }

        private async Task<(bool ok, string msg)> DownloadSegmentedAsync(string url, string dest,
            Dictionary<string, string> headers, long total, IProgress<DownloadProgress> progress,
            CancellationToken cancel, PauseToken pause, DateTime taskStart)
        {
            return await RunSegmentedAsync(url, dest, headers, total, progress, cancel, pause,
                mergeMode: _writeMode == WriteMode.SegmentedFiles, taskStart: taskStart).ConfigureAwait(false);
        }

        /// <summary>
        /// 分片下载核心。mergeMode=false 直写同一文件；true 走"独立分片 + 边合并"。
        /// 两条路径共用同一套分片规划、重试、限流制动、停滞看门狗与进度上报逻辑，
        /// 只有"数据往哪儿写"这一处不同 —— 避免同一套逻辑维护两份。
        /// </summary>
        private async Task<(bool ok, string msg)> RunSegmentedAsync(string url, string dest,
            Dictionary<string, string> headers, long total, IProgress<DownloadProgress> progress,
            CancellationToken cancel, PauseToken pause, bool mergeMode, DateTime taskStart)
        {
            // 每次重跑（含换链重试）都重建流视图，避免播放器读到上一轮的旧分片
            _streamMap = null;
            _boostImpl = null;

            // 【2026-10-25 新增】直链放进"可热切换的盒子"。
            //
            // worker 闭包通过 linkBox.Url 取链，而不是捕获参数 url ——
            // 这样后台预取任务换链时，**在飞的连接不受影响**，
            // 只有"下一次建连"才会用上新链，属于无损热切换。
            var linkBox = new LinkBox
            {
                Url = url,
                IssuedTicks = DateTime.UtcNow.Ticks,
                Version = 0,
            };

            var parts = Split(total, _threads);
            string metaPath, partsDirBase;
            ResolvePaths(dest, out partsDirBase, out metaPath);
            // 只有独立分片模式才真的用到分片目录；共写模式不用（但仍保留 meta 路径规划）
            string partsDir = mergeMode ? partsDirBase : null;

            // 把"实际切了几片"明明白白打出来。
            // 用户调大线程数却只跑出 7 个连接时，这一行能让原因立刻可见。
            if (parts.Count > 0)
            {
                long segBytes = parts[0].End - parts[0].Start + 1;
                Log?.Invoke(string.Format(
                    "分片规划: 文件 {0}，并发连接上限 {1}，切为 {2} 片，每片约 {3}",
                    Fmt(total), _threads, parts.Count, Fmt(segBytes)));
                if (parts.Count < _threads)
                {
                    // 片数少于线程数，说明文件还不够大，撑不起这么多连接。
                    // 这不是 bug：此时每条连接都能吃满，速度已经到顶。
                    Log?.Invoke(string.Format(
                        "说明: 该文件只切出 {0} 片（少于上限 {1}），因为文件偏小；此时每条连接都能吃满，速度已接近该文件的上限。",
                        parts.Count, _threads));
                }
            }

            // ==================== 分片规划覆盖性断言（2026-10-14） ====================
            // 🚨 分片规划**必须完整覆盖 [0, total)**。
            // 出过一次：变长分片的 nMid 被 maxSegments 夹小后按它重算片大小，
            // 导致尾部 15.4MB 根本没被切出来 → 分片全部下完、meta 完整、目标文件却差一截，
            // 而且 .qparts 已清空、无法续传，只能整文件重下（用户实测 4.97GB 文件踩中）。
            // 这里在进入下载前就把"有没有缺口"暴露到日志，别再让用户自己发现文件短了。
            if (parts.Count > 0)
            {
                long covered = 0;
                bool contiguous = true;
                long expect = 0;
                foreach (var p in parts)
                {
                    if (p.Start != expect) { contiguous = false; break; }
                    covered = p.End + 1;
                    expect = p.End + 1;
                }
                if (!contiguous || covered != total)
                {
                    Log?.Invoke(string.Format(
                        "⚠️ 分片规划异常：{0} 片、覆盖到 {1}，而文件应为 {2}（缺口 {3} 字节）。"
                        + "这会导致目标文件缺失尾部数据且无法续传 —— 请把此行日志反馈给开发者。",
                        parts.Count, covered, total, total - covered));
                }
            }

            var plan = LoadPlan(metaPath);

            // ==================== 老任务进度保护（2026-10-14） ====================
            // 有旧进度时**绝不重建 plan**：分片算法升级（如头部变长分片）后，
            // 同一文件重算出来的 parts 与旧 .qmeta 必然不同。若不保护，
            // 升级后所有未完成任务都会从 0 重新下载（用户看到"进度清零"）。
            bool hasOldProgress = plan != null && plan.Total == total
                                  && plan.Parts != null && plan.Parts.Count > 0
                                  && System.Linq.Enumerable.Any(plan.Parts, p => p.W > 0);
            if (hasOldProgress)
            {
                Log?.Invoke(string.Format(
                    "续传: 沿用 .qmeta 中已有的分片规划（{0} 片），不因算法升级而重下。",
                    plan.Parts.Count));
            }
            else if (plan == null || plan.Total != total || plan.Parts.Count != parts.Count || !PartsEqual(plan.Parts, parts))
            {
                plan = new DownloadPlan { Total = total, Parts = new List<PartPlan>() };
                foreach (var p in parts)
                    plan.Parts.Add(new PartPlan { S = p.Start, E = p.End, W = 0 });
                SavePlan(metaPath, plan);
            }

            // ---- 落盘准备：两种方式在这里分道扬镳 ----

            // 已合并进目标文件的分片数 / 字节数（仅 mergeMode 有意义）
            int mergedCount = 0;
            long mergedBytes = 0;
            // 第 mergedCount 片之内、已经合并进目标文件的字节数。
            // 有了它才能"边落盘边合并"：合并进度不必停在分片边界上。
            long mergedInHead = 0;

            // 分片"已完成"标记（仅 mergeMode 使用）：合并线程据此判断能不能安全删掉
            // 某个分片文件 —— 必须等 worker 关闭文件流之后才能删，否则 worker 后续的
            // 写入会落进一个已删除的文件，数据静默丢失。
            //
            // 【2026-10-24 修：容量必须留出余量】
            // 动态窃取（SplitLongestPartIfNeeded）会往 plan.Parts **追加**新片 ——
            // 原来这里按 plan.Parts.Count 精确分配，一旦窃取就会 **数组越界**。
            // 这正是二开版当初把动态窃取整个删掉的原因（代码被删后只留下注释）。
            // 原版的做法是留 4 倍余量；这里同样处理，并在追加处判断是否真的还能再加。
            int partCapacity = Math.Max(plan.Parts.Count, plan.Parts.Count * 4);
            int[] partDone = new int[partCapacity];

            // 【2026-11-10 新增】每个分片「最后一次有新字节落盘」的时刻（NowMs）。
            // 供 TryHelpOtherPart 判断"这一路是不是卡住了"：
            // 剩余量虽小、但已经 3 秒没动静 → 值得别的 worker 接管。
            // 与 partDone 一样按 partCapacity 留余量（动态追加新片会用到后面的槽位）。
            long[] partLastWriteMs = new long[partCapacity];
            // 【2026-11-15 学 Gopeed·tailSample】每片的速率采样：
            // reporter 每秒把 (该片已写字节, 采样时刻) 记一份，互助判据据此算
            // "按当前速率还要磨多久"，从而抓住"慢但在写"的长尾连接。
            long[] partBytesAtSample = new long[partCapacity];
            long[] partSampleMs = new long[partCapacity];

            // 【2026-11-17 新增·防线一】每片"可疑后自动重下对比"的次数。
            // 存在内存数组即可：续传重启后清零是可接受的（新会话重新给机会，不会卡死）。
            int[] extraDl = new int[partCapacity];

            if (mergeMode)
            {
                // 【关键】绝不预分配目标文件。
                // 直写模式会 SetLength(total) 把空间一次占掉，但在这里那等于自毁：
                // 文件一开就是满尺寸、中间全是零，播放器读到的是一片空洞，
                // "边下边播"这个唯一的卖点当场作废。所以目标文件必须从 0 开始长。
                try
                {
                    Directory.CreateDirectory(partsDir);
                    ApplyHidden(partsDir);
                }
                catch (Exception ex)
                {
                    return (false, "无法创建分片目录 " + partsDir + ": " + ex.Message);
                }

                // 目标文件当前长度 = 已合并进它的字节数。
                // merge 模式只 append、从不回写，所以文件长度天然就是"连续前缀"的长度，
                // 不需要（也不能）按分片边界对齐 —— 现在支持"边落盘边合并"，
                // 合并进度本来就停在某一片的中间。
                long have = 0;
                try { if (File.Exists(dest)) have = new FileInfo(dest).Length; } catch { }
                if (have > total) have = total;

                // 🚨🚨【2026-11-03 修·关键】由已合并字节数反推"合并进度停在哪一片"，
                //   **必须按偏移区间去找，绝不能按索引顺序累加分片大小**。
                //
                // 【为什么】动态窃取（SplitLongestPartIfNeeded）与尾部收缩
                // （TryYieldTailOfPart）都会往 plan.Parts **末尾追加**新片，而新片的
                // 区间落在被切那片的后半段 —— 于是 **索引顺序 ≠ 偏移顺序**。
                // 本次实测的 .qmeta 就是活证据：
                //   p000000..p000005 是 973460 字节的大片（偏移 0 ~ 4867299），
                //   p000025..p000035 却是偏移 5029543 起的 81121 字节小片，
                //   而 p000006..p000024 覆盖的是 5029543 之后的各段。
                // 按索引累加会把 mergedCount 算成 9，于是：
                //   ① 2157 行那个循环**删掉 p000007、p000008 两个还没合并的分片文件**；
                //   ② 合并线程从"目标文件当前长度"重新定位时，没有任何分片覆盖该偏移
                //      → `pick < 0` → 立刻 break，目标文件停在旧长度；
                //   ③ 收尾校验报「合并后目标文件大小不符」。
                // 实录：期望 10708056、实际 6882685，且目标文件 LastWriteTime
                // 还是**上一次运行**的时间（本次根本没写进去一个字节），
                // 而进度条却是 100%（.qmeta 里各片 W 都被记成满）。
                //
                // 【判据】"已合并"不是"索引在前"，而是"**区间完全落在 [0, have) 之内**"。
                int headIdx = -1;              // 覆盖偏移 have 的那一片（合并进度停在这里）
                if (have < total)
                {
                    for (int i = 0; i < plan.Parts.Count; i++)
                    {
                        if (plan.Parts[i].S <= have && have <= plan.Parts[i].E)
                        { headIdx = i; break; }
                    }

                    // 兜底：have 落在所有片区之外（分片规划出现空洞）。
                    // 这种目标文件的内容不可信 —— 截断到"最后一个完全在 have 之前的片"
                    // 的末尾，把中间那段可疑数据丢掉重下。
                    if (headIdx < 0)
                    {
                        long safe = 0;
                        for (int i = 0; i < plan.Parts.Count; i++)
                            if (plan.Parts[i].E + 1 <= have && plan.Parts[i].E + 1 > safe)
                                safe = plan.Parts[i].E + 1;
                        Log?.Invoke(string.Format(
                            "边合并: 目标文件长度 {0} 落在所有分片区间之外（分片规划有空洞），"
                            + "已截断到 {1} 重下。", have, safe));
                        try
                        {
                            using (var fs = new FileStream(dest, FileMode.Open, FileAccess.Write,
                                       FileShare.ReadWrite | FileShare.Delete))
                                fs.SetLength(safe);
                        }
                        catch { }
                        have = safe;
                        for (int i = 0; i < plan.Parts.Count; i++)
                        {
                            if (plan.Parts[i].S <= have && have <= plan.Parts[i].E)
                            { headIdx = i; break; }
                        }
                    }
                }

                mergedBytes = have;
                mergedInHead = headIdx >= 0 ? have - plan.Parts[headIdx].S : 0;
                // mergedCount 的语义改成"合并进度所在片的索引"（找不到就是"全部合并完"）。
                mergedCount = headIdx >= 0 ? headIdx : plan.Parts.Count;

                // 对账：目标文件尾部那一段必须是"从头部片的分片文件里读来的"。
                // 若分片文件比它短，说明目标文件里混进了来路不明的字节，
                // 只能把这一段截掉重来 —— 宁可少一点，也不能产出内容错误的文件。
                if (headIdx >= 0 && mergedInHead > 0)
                {
                    long headLen = 0;
                    try
                    {
                        var hfi = new FileInfo(PartPath(partsDir, headIdx));
                        if (hfi.Exists) headLen = hfi.Length;
                    }
                    catch { }
                    if (headLen < mergedInHead)
                    {
                        Log?.Invoke(string.Format(
                            "边合并: 目标文件尾部 {0} 字节在分片 {1} 中找不到对应数据，已截除重下（内容正确优先于省流量）。",
                            Fmt(mergedInHead), headIdx));
                        try
                        {
                            using (var fs = new FileStream(dest, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                                fs.SetLength(plan.Parts[headIdx].S);
                        }
                        catch { }
                        mergedInHead = 0;
                        mergedBytes = plan.Parts[headIdx].S;
                    }
                }

                // 与磁盘对账：以分片文件的真实长度为准。
                // sidecar 里的 W 是"已写入"的记账，但缓冲未落盘时进程被杀，
                // 记账会大于真实文件长度；反过来也可能因删除失败而残留多余字节。
                // 两种偏差都会让续传写到错误位置，所以这里强制以磁盘为准。
                //
                // ⚠️ 必须遍历**全部分片**（不能从 mergedCount 开始）：
                //    索引顺序 ≠ 偏移顺序，头部片的索引可能比某些未合并片的索引还大。
                for (int i = 0; i < plan.Parts.Count; i++)
                {
                    long sz = plan.Parts[i].E - plan.Parts[i].S + 1;

                    // 区间完全落在已合并前缀之内 → 这片早就合并完了，分片文件该已删除。
                    // 残留就清掉，记账补满，绝不能再当成"未下载"去重下。
                    if (plan.Parts[i].E < have)
                    {
                        plan.Parts[i].W = sz;
                        try { File.Delete(PartPath(partsDir, i)); } catch { }
                        continue;
                    }

                    long len = 0;
                    try
                    {
                        var fi = new FileInfo(PartPath(partsDir, i));
                        if (fi.Exists) len = fi.Length;
                    }
                    catch { }
                    if (len > sz)
                    {
                        try
                        {
                            using (var fs = new FileStream(PartPath(partsDir, i), FileMode.Open,
                                       FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                                fs.SetLength(sz);
                        }
                        catch { }
                        len = sz;
                    }

                    // 头部片：目标文件里已经有一截是它的数据，磁盘上的分片文件通常更短
                    // （那一截已合并后并不删片，直到整片合并完）。记账取两者较大值，
                    // 保证 worker 从"目标文件末尾"继续写，而不是把已合并的部分重下一遍。
                    if (i == headIdx && len < mergedInHead) len = mergedInHead;

                    plan.Parts[i].W = len;
                    // 磁盘上已经完整的分片直接标记完成。
                    // 这一步不能省：worker 见到"本片已完整"会直接跳过、不置标记，
                    // 而合并线程要等标记才敢删文件 —— 两边互相干等，实测会死锁
                    // （续传时目标文件卡在某个分片边界上再也不动）。
                    if (len >= sz)
                        partDone[i] = 1;
                }
                SavePlan(metaPath, plan);

                Log?.Invoke(string.Format(
                    "写入方式: 独立分片 + 边合并（可边下边播）。分片落盘于 {0}，合并后按序追加到目标文件并立即删除分片，峰值占用约 1×。",
                    partsDir));

                // 空间预检：merge 模式不预分配，所以"磁盘满"不会在建文件时暴露，
                // 而是下载到一半才炸，还会留下分片目录垃圾。提前算一次，明确拒绝。
                try
                {
                    string root = Path.GetPathRoot(Path.GetFullPath(dest));
                    if (!string.IsNullOrEmpty(root))
                    {
                        var di = new DriveInfo(root);
                        if (di.IsReady)
                        {
                            long need = total - mergedBytes;
                            if (di.AvailableFreeSpace < need)
                            {
                                return (false, string.Format(
                                    "磁盘空间不足：本次还需 {0}，而 {1} 仅剩 {2}。请清理空间后重试（已合并的部分会保留，可续传）。",
                                    Fmt(need), root, Fmt(di.AvailableFreeSpace)));
                            }
                            Log?.Invoke(string.Format("空间预检: 本次还需 {0}，{1} 剩余 {2}，充足。",
                                Fmt(need), root, Fmt(di.AvailableFreeSpace)));
                        }
                    }
                }
                catch { }
            }
            else
            {
                // 预分配目标文件：空间立即预留，也避免中途磁盘满
                try
                {
                    using (var fs = new FileStream(dest, FileMode.OpenOrCreate, FileAccess.Write,
                               FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None))
                        fs.SetLength(total);
                }
                catch (Exception ex)
                {
                    return (false, ex.GetType().Name + ": " + ex.Message);
                }
            }

            var queue = new ConcurrentQueue<int>();
            // 🚨【2026-11-03 修】不能写 `for (i = mergedCount; ...)`：
            //   索引顺序 ≠ 偏移顺序（见上面 mergedCount 处的长注释），
            //   按索引切一刀会**漏掉索引小但偏移大的未完成片**，
            //   它们永远进不了队列 → 永远下不完。
            //   正确判据：区间完全落在已合并前缀之内的才算"已完成"。
            for (int i = 0; i < plan.Parts.Count; i++)
            {
                if (mergeMode && plan.Parts[i].E < mergedBytes) continue;   // 已合并
                queue.Enqueue(i);
            }

            // ---- 动态窃取的配套状态（2026-10-24 从原版补回）----
            var splitLock = new object();   // 保护 plan.Parts.Add + queue.Enqueue 的原子性
            int splitCount = 0;             // 累计切分次数（诊断用）
            // 【2026-10-31 尾部收缩】累计因"均分给所有连接"而追加的片数（诊断用）。
            // 与 splitCount 分开统计：前者是"切一刀变两片"，后者是"切 N 刀变 N+1 片"，
            // 混在一起看不出收尾到底摊薄到了什么程度。
            int tailShrinkCount = 0;

            // ---------------- 边下边播：优先分片 ----------------
            // 播放器的 Range 请求会走到 _boostImpl：把覆盖该区间的分片塞进优先队列。
            // 同一片可能同时出现在普通队列和优先队列里，用 claimed 保证只有一个
            // worker 真正去下它（否则两个 worker 会同时写同一个分片文件）。
            var boostQueue = new ConcurrentQueue<int>();
            // 【2026-10-24】claimed/boosted 同样要留出动态窃取追加的余量（见 partDone 的注释）。
            var claimed = new int[partCapacity];   // 0=未认领，1=已认领/已完成

            // 【2026-11-15 新增】被放弃的分片。
            // 【为什么需要】原来"片重试耗尽"直接让 worker `return` 永久退出 ——
            // CDN 全局慢时（实测 4KB/10 秒），256 路 worker 会在几分钟内一批批
            // 死光，连接数从 256 单调掉到个位数（用户实测截图 14/256）。
            // 现在：片耗尽重试 → 记进这里（不再重试、不参与完成判定），
            // **worker 继续领别的片**；任务收尾时若这里有内容，按"部分分片失败"上报。
            var abandonedParts = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
            var boosted = new int[partCapacity];   // 同一片只进一次优先队列
            var boostPreemptBox = new long[1];         // 上次为播放抢占的时间（节流）

            Func<long, long, int> enqueueBoost = (rawStart, rawEnd) =>
            {
                if (rawEnd < rawStart) return 0;
                long s = Math.Max(0, rawStart);
                long e = Math.Min(total - 1, rawEnd);
                int n = 0;
                for (int i = 0; i < plan.Parts.Count && n < 128; i++)
                {
                    var p = plan.Parts[i];
                    if (p.E < s || p.S > e) continue;              // 不相交
                    if (Volatile.Read(ref claimed[i]) != 0) continue;  // 已在下/已完成
                    long size = p.E - p.S + 1;
                    if (Volatile.Read(ref p.W) >= size) continue;      // 已下完
                    if (Interlocked.CompareExchange(ref boosted[i], 1, 0) != 0) continue;
                    boostQueue.Enqueue(i);
                    n++;
                }
                return n;
            };

            long done = 0;
            foreach (var p in plan.Parts)
                done += p.W;

            var errors = new List<string>();
            var errLock = new object();
            int cancelled = 0;

            // 【新增】区分"中断"到底是谁导致的。
            // cancelled 这个标志被四种情形共用：① 用户主动取消（外部 cancel 令牌）
            // ② 反压重试延迟被取消 ③ 服务器不支持 Range ④ 看门狗判定停滞（这个已有 stalledFlag）。
            // 只有 ① 才应该清掉半成品；②③ 是环境问题，清掉等于毁掉用户几小时的进度。
            // 判据用 cancel.IsCancellationRequested 最可靠：只有 UI 真点了取消才会置位，
            // watchdog 取消和 range-not-supported 都不会碰外部令牌。
            int userCancelled = 0;

            // 用**整个任务**的起始时刻，而不是本次尝试的起始时刻：
            // 直链失效会触发重新取链并重跑一次，若按"本次尝试"计时，
            // 收尾报告会把总耗时说成只有最后一次尝试的几秒，速度虚高好几倍，
            // 用户拿这个数去调并发就会被带偏。
            var t0 = taskStart;

            // 合并线程已合并的字节数，供 5 秒诊断日志跨线程读取
            long[] mergedBox = new long[] { mergedBytes };

            // 独立分片模式才提供流式读取视图：
            // 目标文件是连续前缀，未合并的分片则从各自的分片文件读。
            // （共写同一文件时文件里有空洞，不能拿来串流。）
            if (mergeMode)
                _streamMap = new StreamMap(dest, plan, partsDir, mergedBox);

            // 「所有 worker 都已结束，只剩合并线程在收尾」的标志（跨线程用 Volatile 读写）。
            //
            // 【为什么需要】收尾阶段 done 不再增长（数据早就下完了），但磁盘 I/O 还在跑。
            // 若进度上报线程不知道这件事，会：① 把"无数据"误判成网络停滞而主动中止；
            // ② 界面冻结在「100% + 速度 0」，用户以为卡死（实测反馈「就显示 0 kb 不动」）。
            // 有了这个标志，reporter 就能在收尾期改为上报「正在合并分片」并跳过停滞判定。
            bool[] workersDoneBox = new bool[1];

            // ==================== 慢连接抢占：采样状态 ====================
            //
            // 按 worker 编号（不是分片编号）索引：看门狗要问的是"第 i 条连接现在跑多快"，
            // 而一条连接同一时刻只处理一片。
            //
            // 尺寸用 MaxRealConcurrency 而不是 workerCount —— 因为 workerCount 要到
            // 更后面才算得出来，而采样要挂在先启动的进度循环上。workerNo 恒 < workerCount
            // ≤ MaxRealConcurrency，故这个尺寸永远够用。
            var wCurPart = new int[MaxRealConcurrency];      // 当前片索引，-1 = 空闲
            var wStart = new long[MaxRealConcurrency];       // 本片开始时刻
            var wLastTick = new long[MaxRealConcurrency];    // 上次采样时刻
            var wLastW = new long[MaxRealConcurrency];       // 上次采样时的 part.W
            var wLastIdx = new int[MaxRealConcurrency];      // 上次采样时的片索引（换片则重置基线）
            var wCts = new CancellationTokenSource[MaxRealConcurrency];   // 片级取消源
            for (int i = 0; i < MaxRealConcurrency; i++)
            {
                wCurPart[i] = -1;
                wLastIdx[i] = -1;
            }
            // 按分片索引：该片被抢过几次、上次何时被抢
            var partPreempt = new int[plan.Parts.Count];
            var partLastPreempt = new long[plan.Parts.Count];
            int preemptedCount = 0;   // 累计抢占次数（收尾诊断用）
            // 各路瞬时速度（两遍扫描用：第一遍采样、第二遍按结果抢占）
            var wInstBps = new long[MaxRealConcurrency];
            bool overallSlowLogged = false;   // "整体限速"提示只打一次，避免刷屏

            // 播放器请求优先分片时，如果所有 worker 都在忙，光排队要等到某一路
            // 把当前分片下完（可能几分钟）。这里主动掐掉 1~2 路「已写字节最少」的连接，
            // 让它们重新入队，腾出连接立刻去下优先分片 —— part.W 保留，不丢进度。
            _boostImpl = (rawStart, rawEnd) =>
            {
                int n = enqueueBoost(rawStart, rawEnd);
                if (n <= 0) return 0;

                long now = NowMs();
                long prev = Interlocked.Exchange(ref boostPreemptBox[0], now);
                if (now - prev < 1500) return n;    // 节流：别被频繁 seek 拖成重连风暴

                bool idle = false;
                for (int k = 0; k < wCurPart.Length; k++)
                    if (Volatile.Read(ref wCurPart[k]) < 0) { idle = true; break; }
                if (idle) return n;                  // 有闲着的 worker，它们会直接领优先片

                // 找两个「不在优先区间、已写字节最少」的 worker（浪费最小）
                int best1 = -1, best2 = -1;
                long least1 = long.MaxValue, least2 = long.MaxValue;
                for (int k = 0; k < wCurPart.Length; k++)
                {
                    int cur = Volatile.Read(ref wCurPart[k]);
                    if (cur < 0) continue;
                    var p = plan.Parts[cur];
                    if (p.E >= rawStart && p.S <= rawEnd) continue;   // 正在下播放要的片，别掐
                    long written = Volatile.Read(ref p.W);
                    if (written >= p.E - p.S + 1) continue;
                    if (written < least1)
                    {
                        best2 = best1; least2 = least1;
                        best1 = k; least1 = written;
                    }
                    else if (written < least2)
                    {
                        best2 = k; least2 = written;
                    }
                }
                int[] picks = new int[] { best1, best2 };
                foreach (int k in picks)
                {
                    if (k < 0) continue;
                    var cts = Volatile.Read(ref wCts[k]);
                    if (cts == null) continue;
                    try { cts.Cancel(); } catch { }
                }
                return n;
            };

            /// <summary>
            /// 慢连接抢占：采样各路瞬时速度，掐掉明显落后于众人的那几路。
            /// 移植自云析 YunX Agent.md §5.3.1。
            ///
            /// 判定阈值 = max(12KB/s, 本任务平均单连接速度 / 2)。
            /// 用"平均值的一半"而不是绝对值，是为了自适应：整站都快时门槛自动抬高，
            /// 不会因为绝对下限太低而误伤；整站都慢时由 12KB/s 兜底，不至于全都判慢。
            /// </summary>
            void PreemptSlowChunks(double speedBps, int totalWorkers)
            {
                int inflight = 0;
                for (int i = 0; i < wCurPart.Length; i++)
                    if (Volatile.Read(ref wCurPart[i]) >= 0) inflight++;
                if (inflight == 0) return;

                // ⚠️ 注意：这里**不能**用 speedBps / inflight 当作"平均单连接速"。
                //
                // speedBps 是全局 EWMA 速度，带滞后；而 inflight 是**当前**在飞数。
                // 两者不同步会算出荒谬的阈值。实测踩到（2026-10-02）：
                //   场景"先快后慢"（前 14 片在本地飞快完成 → EWMA 冲到 357KB/s，
                //   随后只剩 6 片慢片在磨）→ 阈值被抬到 357/6/2 = 29.8 KB/s，
                //   而 6 路实际只有 10 KB/s → 全部判"慢" → 误判成"整体限速" → 抢占完全不生效。
                //   日志自相矛盾：「6/6 路都低于阈值 29.8 KB/s（平均单连接仅 59.5 KB/s）」
                //
                // 正确做法：用**本轮实际采样的各路瞬时速度**求平均（下面第一遍算完后才知道）。

                // 收尾阶段：在飞很少时，那几路的速度就是用户看到的总速度，
                // 此时重连握手（~0.5s）远比继续干等便宜 —— 放宽年龄与剩余门槛。
                //
                // 【2026-10-24 改：判据从"绝对 ≤3"改成"相对总量也很少"】
                // 只判绝对 ≤3 会让「剩 5~6 片」这种最常见收尾形态**两个好处都拿不到**，
                // 尤其拿不到「跳过整体限速判定」—— 于是 5 路慢片被当成全局限速，
                // 一次都不抢，只能干等 45 秒看门狗中止。用户实测就是 6/238 路、12KB/s。
                int endgameLimit = Math.Min(PreemptEndgameInflightMax,
                    Math.Max(PreemptEndgameInflight, totalWorkers / PreemptEndgameDivisor));
                bool endgame = inflight <= endgameLimit;
                long minAge = endgame ? PreemptEndgameMinAgeMs : PreemptMinAgeMs;
                long nowMs = NowMs();

                // ---- 第一遍：采样各路瞬时速度，并统计"低于阈值"的条数 ----
                //
                // 【为什么必须先统计】阈值 = max(12KB/s, 平均单连接速/2)，其中 12KB/s
                // 是在"正常单连接 40~80KB/s"的前提下定的。但网盘 CDN 的低配额时段，
                // 单连接可能只有 ~10KB/s —— 此时**所有**连接都低于 12KB/s，
                // 会被全体误判为"慢"，于是每轮掐 2 路、重连后还是慢、下轮再掐……
                //
                // 实测症状（2026-10-02 用户日志）：
                //   运行中: 2.53 MB/s，活跃连接 254/256 → 单连接仅 10 KB/s
                //   慢连接抢占: 本轮掐掉 2 路（阈值 12.0 KB/s，在飞 256 路）  ← 每 5 秒一次，不停
                // 结果是**持续重建连接**：白白增加 TLS 握手与网络栈压力（用户感觉"卡"），
                // 而总速一点没涨。
                //
                // 所以：若"慢连接"占了多数，说明这是**整体限速**而非个别坏节点，本轮不抢。
                // 第一遍：采样各路瞬时速度，并累计求和（用于算真实的平均单连接速）
                long sumBps = 0;
                int sampled = 0;
                for (int i = 0; i < wCurPart.Length; i++)
                {
                    int idx = Volatile.Read(ref wCurPart[i]);
                    if (idx < 0) { wInstBps[i] = -1; continue; }

                    long w = plan.Parts[idx].W;

                    // 换片了 → 重置采样基线，本轮不计入统计（避免拿上一片的字节数算速度）
                    if (wLastIdx[i] != idx)
                    {
                        wLastIdx[i] = idx;
                        wLastTick[i] = nowMs;
                        wLastW[i] = w;
                        wInstBps[i] = -1;      // -1 = 本轮无有效样本
                        continue;
                    }

                    long dtMs = nowMs - wLastTick[i];
                    if (dtMs <= 0) { wInstBps[i] = -1; continue; }

                    long instBps = (long)((w - wLastW[i]) * 1000.0 / dtMs);
                    wLastTick[i] = nowMs;      // 采样窗口照常推进（下一轮仍是 5 秒窗口）
                    wLastW[i] = w;

                    // 【关键】年龄不够的**既不计入统计、也不参与抢占**：
                    // 刚建立的连接还没跑起来，瞬时速度天然接近 0，
                    // 会把"启动爬坡期"整体误判成"整体限速"。
                    //
                    // 实测（用户 2026-10-02 日志，512 档）：
                    //   11:33:50 开始 → 11:33:56（仅 6 秒）就报
                    //   「整体限速中：335/339 路都低于阈值 12.0 KB/s（平均单连接 840 B/s）」
                    // ——那不是真实速度，是连接还没开始传数据。
                    //
                    // 抢占那边本来就要求 age >= minAge，这里用**同一门槛**，语义自洽。
                    //
                    // ⚠️ 必须同时置 -1：否则第二遍统计仍会把它们算进 slowCount，
                    //    出现「8/2 路都低于阈值」这种自相矛盾的日志（实测踩到）。
                    if (nowMs - wStart[i] < minAge)
                    {
                        wInstBps[i] = -1;
                        continue;
                    }

                    wInstBps[i] = instBps;
                    sumBps += instBps;
                    sampled++;
                }

                // 阈值基于**本轮实际采样**的平均单连接速（无 EWMA 滞后）
                long avgPerConn = sampled > 0 ? sumBps / sampled : 0;
                long threshold = Math.Max(PreemptMinBps, avgPerConn / 2);

                // 第二遍：统计低于阈值的路数
                int slowCount = 0;
                for (int i = 0; i < wCurPart.Length; i++)
                    if (wInstBps[i] >= 0 && wInstBps[i] < threshold) slowCount++;

                // ⚠️ 收尾阶段（在飞 ≤ 3）**不做**整体限速判定：
                //   ① 样本太少（1~3 路），统计上不可靠 —— 1/1 路慢就会被判成"整体慢"；
                //   ② 收尾恰恰是**最需要抢占**的时候：只剩几路在磨，那几路的速度
                //      就是用户看到的总速度，重连换节点远比继续干等便宜。
                // 这两个机制曾互相打架（实测：进度 19/20、在飞 1 路时被误判"整体限速"
                // 而放弃抢占，最后一片只能干等）。
                // 非收尾阶段 + 样本不足（多在启动爬坡期）：**不动作**。
                // 此时数据不可靠 —— 既不该下"整体限速"的结论，也不该抢占
                // （否则又会回到"每轮空掐几路"的老问题）。
                // 收尾阶段（在飞 ≤3）不受此限：那几路的速度就是用户看到的总速度，该抢就抢。
                if (!endgame && sampled < PreemptOverallSlowMinSamples)
                    return;

                if (!endgame && slowCount * 2 >= sampled)
                {
                    // 整体限速：抢占无意义（掐掉重连还是慢），而且有害（持续重建连接）。
                    if (!overallSlowLogged)
                    {
                        overallSlowLogged = true;
                        Log?.Invoke(string.Format(
                            "整体限速中：{0}/{1} 路都低于阈值 {2}/s（本轮实测平均单连接 {3}/s）。" +
                            "这属于服务端整体配额低、而非个别慢节点，已暂停抢占以免无谓重连。",
                            slowCount, sampled, Fmt(threshold), Fmt(avgPerConn)));
                    }
                    return;
                }
                overallSlowLogged = false;

                // ---- 第二遍：对确认偏慢的连接执行抢占 ----
                int taken = 0;
                for (int i = 0; i < wCurPart.Length && taken < PreemptPerTick; i++)
                {
                    int idx = Volatile.Read(ref wCurPart[i]);
                    if (idx < 0) continue;

                    long instBps = wInstBps[i];
                    if (instBps < 0 || instBps >= threshold) continue;   // 本轮无样本 / 不慢

                    long w = plan.Parts[idx].W;
                    if (nowMs - wStart[i] < minAge) continue;          // 还在建连/爬坡
                    if (!endgame)                                       // 收尾阶段不要求剩余量
                    {
                        var pp = plan.Parts[idx];
                        long remain = (pp.E - pp.S + 1) - w;
                        if (remain < PreemptMinRemain) continue;
                    }
                    // 【2026-10-06】收尾期放宽上限与冷却 —— 只剩几路时多抢几次成本极低，
                    // 而"抢满就永久放弃"会让尾部那几片干等到被看门狗中止（用户实测）。
                    int maxPreempt = endgame ? PreemptMaxEndgame : PreemptMax;
                    long cooldownMs = endgame ? PreemptEndgameCooldownMs : PreemptCooldownMs;
                    if (partPreempt[idx] >= maxPreempt) continue;
                    if (partLastPreempt[idx] != 0
                        && nowMs - partLastPreempt[idx] < cooldownMs) continue;

                    // 命中：只掐这一片的连接。已写字节保留在 part.W，
                    // 重新入队由 worker 的 catch 负责 —— 这里不做任何破坏性动作。
                    partPreempt[idx]++;
                    partLastPreempt[idx] = nowMs;
                    var cts = Volatile.Read(ref wCts[i]);
                    if (cts != null)
                    {
                        try { cts.Cancel(); } catch { }
                    }
                    taken++;
                }

                if (taken > 0)
                {
                    Log?.Invoke(string.Format(
                        "慢连接抢占: 本轮掐掉 {0} 路（阈值 {1}/s，在飞 {2} 路{3}），" +
                        "被抢分片保留已写字节并重新排队。",
                        taken, Fmt(threshold), inflight, endgame ? "，收尾阶段" : ""));
                }
            }

            // 停滞看门狗需要一个能真正掐断读循环的令牌。
            // 只设 cancelled 标志是不够的——worker 正卡在 ReadAsync 上，
            // 不主动取消就只能力等 TCP 超时（可能几分钟），界面一直假死。
            // 这里做链接令牌：外部取消 + 看门狗取消，任一触发都会真的断掉。
            var watchdog = new CancellationTokenSource();
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, watchdog.Token))
            {
                var cancelToken = linked.Token;

                void AddError(string e)
                {
                    lock (errLock)
                        errors.Add(e);
                }

                // 进度/落盘监视任务（按 200ms 报进度、约 1s 落一次 sidecar 用于断点续传）
                var stop = new CancellationTokenSource();

                // ---- 停滞看门狗 ----
                // 并发过高时最糟的结局不是报错，而是"看起来在跑、其实一条数据都不动"：
                // 所有连接都在等超时，界面显示速度 0，用户完全不知道该怎么办。
                // 这里用"已下载字节数连续 StalledSeconds 秒无增长"作为判据主动收尾，
                // 给出明确原因和下一步建议，而不是无限期地挂着。
                const int StalledSeconds = 45;
                long lastProgressBytes = 0;
                int stalledFlag = 0;

                /// <summary>
                /// 1 = 本次中止是"收尾阶段速度过低"（慢速爬行）而非"零字节停滞"。
                /// <para>【2026-11-10】收尾慢速已不再中止任务（改由 TryHelpOtherPart 消化），
                /// 所以 crawlFlag 现在恒为 0。保留它只是为了不动下面那段返回值判断的结构。</para>
                /// </summary>
                int crawlFlag = 0;
                // 【2026-11-09】收尾诊断日志的限频戳（每 5 秒最多打一行）
                long lastCrawlDiagMs = 0;

                // 诊断用：当前有多少条连接正真在传数据。
                // 速度上不去时，问题无非两种：
                //   a) 连接数够但每条都很慢  → 服务端/CDN 限速，客户端无解
                //   b) 连接数根本不够        → 客户端侧有问题，能优化
                // 没有这个数字就只能猜，所以必须能观测。
                int activeConns = 0;

                // ==================== 【2026-11-15 尾部掉速第二轮修复】====================
                // 用户实测：收尾阶段「活跃=0/256、剩57片、速度 95B/s」，
                // 换链后速度有提升但连接数只有 1~2 个（开的是 256 线程）。
                // 修复组合：① 剩余 ≤16MB 视为「收尾」，限流不再收窄、软闸门直接放行
                // （收尾的请求风暴无害，收并发只有害处）；② 停滞换链判据加字节维度
                // （57 片 > 32 片上限的盲区）；③ 慢读重连门槛 2→12KB/s 对齐 YunX。
                // 16MB 的依据：收尾阶段剩余几 MB 时，即使单连接 40KB/s，
                // 全并发几秒也能冲完 —— 此时任何"省请求"的保护都是负收益。
                const long TailEndgameBytes = 16 * 1024 * 1024;

                /// <summary>当前未完成字节总量（reporter 每秒刷新，供 OnThrottled/软闸门读）。</summary>
                long remainBytesNow = 0;
                /// <summary>当前挂在分片上、还没退出的 worker 数（诊断：并发塌缩定位）。</summary>
                int claimedWorkers = 0;
                /// <summary>当前在「队列空等待循环」里轮询的空闲 worker 数（诊断用）。</summary>
                int idleWorkers = 0;

                // workerCount 要等分片规划完成后才知道，但诊断日志在 reporter 里就要用，
                // 所以用一个可写盒把它桥接过去。
                int workerCountBox = 0;

                // ==================== 【2026-12-10 修·去掉按时间预取换链】====================
                //
                // 【用户实测】夸克下载早期换链后掉速：
                //   19:13:54  3.17 MB/s  4.5%
                //   19:14:10  换链成功 host=dl-pc-zb.drive.quark.cn
                //   19:14:14  1.92 MB/s  4.8%   ← 掉速 40%
                //
                // 【根因】旧逻辑用 LinkTtlSeconds=300（注释"夸克实测 5~10 分钟按 5 分钟估"）
                // 估算 TTL，dueByTime = ageSec >= 300*0.5 = 150 秒，在下载才 4.6% 时就触发预取换链；
                // 换 linkBox.Url 后 256 路连接**新建连时**集体迁移到新 CDN 节点，
                // 新节点 TCP 慢启动 + TLS 握手 → 掉速。而实测夸克直链 Expires 是**小时级**
                // （UC 那条到 02:08，换链时还剩 2 小时），TTL 被严重低估。
                //
                // 【gopeed 对照（决定性调研）】native/gopeed 全仓库**没有任何按时间预取换链**：
                //   · 唯一换链 API 是 pkg/download/asterlink.go:121 ReplacePausedRequest，
                //     被动调用、需先 Pause，Flutter 侧零调用；
                //   · 401/403/412 直接失败（fetcher.go:678-680），重试是重连同一个 URL
                //     （2/5/10s 退避，从 Begin+Downloaded 续传、不丢字节）；
                //   · 抗慢读靠 readTimeout 15s + 64 次重试，不换链。
                // 所以 gopeed 不掉速。
                //
                // 【修法】整体停用主动预取 task —— 换链只走外层主循环收到 401/403/412 的真实失效路径
                // （见 :1686 的 IsSignatureExpired 判断；签名过期时该判断为 true，会正常换链）。
                // 当初加预取是为了兜"99% 真签名过期卡死"（669MB 下到 665MB），
                // 那条路径现在由外层 IsSignatureExpired + tailStall 兜住，无需预取。
                //
                // prefetchStop 保留（下方 finally 里统一 Cancel/Dispose），但不再有 task 使用它。
                var prefetchStop = new CancellationTokenSource();

                var reporter = Task.Run(async () =>
                {
                    var lastSave = DateTime.UtcNow;
                    var lastAdvance = DateTime.UtcNow;
                    var lastDiag = DateTime.UtcNow;
                    var lastPreempt = DateTime.UtcNow;
                    var lastReport = DateTime.UtcNow;

                    // ---- 速度估计：EWMA ----
                    // 200ms 的瞬时速度会剧烈抖动，但原因多半不是网速真变了，而是采样噪声：
                    // 分片切得越细，同一时刻"刚好在换片、正在建连还没出数据"的连接就越多，
                    // 这一拍自然掉得低。用指数加权移动平均把读数平滑掉，
                    // 为什么不用滑动窗口、τ 怎么取值，见 SpeedMeter 的注释。
                    var meter = new SpeedMeter(SpeedTauSec, Interlocked.Read(ref done), DateTime.UtcNow);

                    // 收尾（合并）阶段的独立速度计 —— 量的是"合并吞吐"而不是网速。
                    // 懒创建：只有真的进入收尾才需要它。
                    SpeedMeter mergeMeter = null;

                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(200, stop.Token).ConfigureAwait(false);
                        var now = DateTime.UtcNow;

                        // ---- 收尾阶段判定：worker 全结束，只剩合并线程在把分片 append 进目标文件 ----
                        // 这期间 done 恒等于 total（不再增长），但磁盘 I/O 还在跑。
                        // 必须区别对待：① 不能判网络停滞（否则把正常收尾当故障中止）；
                        // ② 要上报阶段，否则界面冻结在「100% + 速度 0」，用户以为卡死。
                        // ⚠️ 只跳过"抢占/停滞"这两类**网络侧**逻辑；
                        //    诊断快照与每秒 SavePlan（崩溃安全）照常执行。
                        // ⚠️ **必须同时判 mergeMode**：共写模式（SharedFile）根本没有合并阶段，
                        //    若只看标志位，收尾那一瞬会错误地显示「正在合并分片」。
                        bool draining = mergeMode && Volatile.Read(ref workersDoneBox[0]);
                        long d;
                        double speed;
                        if (draining)
                        {
                            long mb = Interlocked.Read(ref mergedBox[0]);
                            if (mergeMeter == null)
                                mergeMeter = new SpeedMeter(SpeedTauSec, mb, now);
                            speed = mergeMeter.Sample(mb, now);   // 收尾期展示"合并吞吐"
                            d = Interlocked.Read(ref done);
                            lastAdvance = now;                    // 收尾不算停滞
                        }
                        else
                        {
                            d = Interlocked.Read(ref done);
                            speed = meter.Sample(d, now);
                        }

                        // 进度上报降频（循环仍 200ms，见 ProgressReportMs 注释）：
                        // 每次 Report 都会往 UI 线程投递回调，WPF 单线程下 512 并发时
                        // 这些投递会持续挤占 UI。降到 500ms 后进度条依然跟手。
                        if ((now - lastReport).TotalMilliseconds >= ProgressReportMs)
                        {
                            lastReport = now;
                            try { Report(progress, d, total, speed, draining ? "正在合并分片" : null); } catch { }
                        }

                        // ---- 慢连接抢占：每 5 秒采样一次 ----
                        // 与诊断日志同频但**独立计时**：抢占是功能性逻辑，
                        // 不该因为诊断日志将来被调整/注释掉就跟着一起停。
                        if (!draining && (now - lastPreempt).TotalSeconds >= PreemptTickSec)
                        {
                            lastPreempt = now;
                            try { PreemptSlowChunks(speed, Volatile.Read(ref workerCountBox)); }
                            catch { /* 抢占失败绝不能影响下载本身 */ }
                        }

                        // ==================== 【2026-11-10 移除·尾部切细】====================
                        // 原来这里由一个 200ms 的 reporter 循环调用 ShrinkLongTailParts，
                        // 把大长尾片切成小片塞回队列。**已删除**，原因：
                        //   ① 切出来的新片需要**别的 worker 来领**，而收尾期空转的 worker
                        //      早就在 WorkerIdleGiveUpMs 之后回家了 —— 切了没人领；
                        //   ② 真正的解法是「worker 干完自己的活别走，主动去接管别人的剩余」
                        //      —— 见 TryHelpOtherPart（对齐 Gopeed helpOtherConnection）。
                        // 现在这段逻辑由 worker 主循环直接驱动，不再需要 reporter 参与。
                        // =================================================================

                        // 每 5 秒采一次样（结构化快照给诊断面板用）。
                        // 关键是看 活跃连接数：
                        //  - 活跃数接近并发上限而速度仍低 → 服务端限速，客户端无解
                        //  - 活跃数明显偏低            → 客户端侧没把连接发出去，能优化
                        if ((now - lastDiag).TotalSeconds >= 5.0)
                        {
                            lastDiag = now;
                            string mergeNote = mergeMode
                                ? string.Format("，已合并 {0}", Fmt(Interlocked.Read(ref mergedBox[0])))
                                : "";
                            int pc = Volatile.Read(ref preemptedCount);
                            // 对端 IP 分布：直接回答"是不是所有连接都挤在同一个 CDN 节点上"。
                            // 若只有 1 个 IP，说明 DNS 没分散，慢连接抢占也难奏效（重连仍是同节点）。
                            string ipNote = DescribePeerIps(url);

                            // ⚠️ 【2026-10-03】这条**逐任务**诊断日志默认关掉了。
                            //    实测：11 个任务同时下时，每 5 秒就往日志里灌 11 行
                            //    「运行中: 0 B/s，活跃连接 49/49，分片进度 0/49，命中 IP …」，
                            //    一分钟 130+ 行，把真正有用的行（开始/完成/失败/重试）全冲掉了。
                            //    普通用户根本不看这些；要排查时打开这个开关即可（诊断面板
                            //    不受影响 —— 它走下面的结构化快照，与日志无关）。
                            if (PerTaskDiagLog)
                            {
                                Log?.Invoke(string.Format(
                                    "运行中: {0}/s，活跃连接 {1}/{2}，分片进度 {3}/{4}{5}{6}{7}",
                                    Fmt((long)speed), Volatile.Read(ref activeConns), Volatile.Read(ref workerCountBox),
                                    plan.Parts.Count(p => p.W >= p.E - p.S + 1), plan.Parts.Count, mergeNote,
                                    pc > 0 ? string.Format("，已抢占 {0} 次", pc) : "",
                                    string.IsNullOrEmpty(ipNote) ? "" : "，" + ipNote));
                            }

                            // ---------------- 并发健康度自动诊断（2026-10-24 新增）--------------
                            // 【为什么加】用户实测「256 并发只跑出 164 路，而且 164 路只有 40 KB/s」，
                            // 光看总数无法判断到底卡在哪。这里把「连接数 / 速度 / 分片 / 限流」
                            // 四者的关系算清楚，只在**确实异常**时打印一次（每类只报一次，不刷屏）。
                            //
                            // 判据（三条互斥，先命中先报）：
                            //   ① 单连接速度过低  —— 每路 < 20 KB/s：CDN 限单连接，加并发无益
                            //   ② 连接数上不去    —— 活跃 < 上限 60%：本地排队/建连问题
                            //   ③ 分片见底        —— 剩余片数 < 并发数：尾部塌缩（动态窃取该介入）
                            try
                            {
                                int act = Volatile.Read(ref activeConns);
                                int wk = Volatile.Read(ref workerCountBox);
                                int remainParts = 0;
                                for (int pi = 0; pi < plan.Parts.Count; pi++)
                                    if (plan.Parts[pi].W < plan.Parts[pi].E - plan.Parts[pi].S + 1) remainParts++;
                                long perConn = act > 0 ? (long)(speed / act) : 0;

                                // 只在跑了足够久、且确实有连接时才判断（避开启动爬坡期）
                                double elapsedSec = (DateTime.UtcNow - taskStart).TotalSeconds;
                                if (elapsedSec > 20 && act > 0 && wk > 0)
                                {
                                    if (perConn > 0 && perConn < 20 * 1024 && !diagSlowConnLogged)
                                    {
                                        diagSlowConnLogged = true;
                                        Log?.Invoke(string.Format(
                                            "【并发诊断】单连接只有 {0}/s（共 {1} 路，总 {2}/s）。"
                                            + "这是夸克 CDN 在**限单连接速度**，不是客户端没开够并发 —— "
                                            + "继续加大并发收益有限（每路都会被限），甚至会因握手开销变大而更慢。"
                                            + "\n建议：并发降到 32~64 试一次；若总速度反而更高，说明之前是高并发在互相挤。",
                                            Fmt(perConn), act, Fmt((long)speed)));
                                    }
                                    else if (act < wk * 6 / 10 && remainParts >= act && !diagFewConnLogged)
                                    {
                                        diagFewConnLogged = true;
                                        Log?.Invoke(string.Format(
                                            "【并发诊断】活跃连接只到 {0}/{1}（{2:P0}），但还有 {3} 片未下完 —— "
                                            + "说明是**本地建连跟不上**，不是没活干。"
                                            + "\n若同时开着多个任务，请把它们加起来看：{4} 个任务 × {1} 路 = {5} 条连接，"
                                            + "很可能超出你账号/网络能承受的总量。建议减少同时下载数，或降低单文件并发。",
                                            act, wk, (double)act / wk, remainParts,
                                            _parallelTasksHint > 0 ? _parallelTasksHint : 1,
                                            (_parallelTasksHint > 0 ? _parallelTasksHint : 1) * wk));
                                    }
                                    else if (remainParts < act && !diagTailLogged)
                                    {
                                        diagTailLogged = true;
                                        Log?.Invoke(string.Format(
                                            "【并发诊断】剩余分片只有 {0} 片，少于并发 {1} 路 —— 尾部塌缩，"
                                            + "速度会自然下降。动态窃取会自动把大片切半补充队列。", remainParts, act));
                                    }
                                }
                            }
                            catch { /* 诊断失败绝不能影响下载 */ }

                            // 结构化快照：给 UI 的诊断面板用（与上面那行日志同源同频）。
                            try
                            {
                                Diagnostics?.Invoke(new DiagnosticsSnapshot
                                {
                                    Name = Path.GetFileName(dest),
                                    Dest = dest,
                                    Speed = speed,
                                    ActiveConnections = Volatile.Read(ref activeConns),
                                    WorkerCount = Volatile.Read(ref workerCountBox),
                                    PartsDone = plan.Parts.Count(p => p.W >= p.E - p.S + 1),
                                    PartsTotal = plan.Parts.Count,
                                    DoneBytes = d,
                                    TotalBytes = total,
                                    PreemptedCount = pc,
                                    MergeMode = mergeMode,
                                    MergedBytes = mergeMode ? Interlocked.Read(ref mergedBox[0]) : 0,
                                    PeerIps = ipNote ?? "",
                                    Stalled = Volatile.Read(ref stalledFlag) != 0,
                                    Timestamp = DateTime.Now,
                                });
                            }
                            catch { /* 诊断上报失败绝不能影响下载 */ }
                        }

                        // 有推进就刷新计时器；没有推进且超时则触发停滞收尾
                        if (d > lastProgressBytes)
                        {
                            lastProgressBytes = d;
                            lastAdvance = now;
                        }                        // 【关键】用户暂停期间不计入停滞判定。
                        // 暂停时 done 必然不增长，若不排除，用户暂停超过 45 秒就会
                        // 被判为"网络停滞"并主动中止 —— 这是错的：暂停是用户的意愿，
                        // 不是故障。恢复后把计时器重置，避免把暂停时长算进停滞窗口。
                        else if (pause != null && pause.IsPaused)
                        {
                            lastAdvance = now;
                        }
                        else if ((now - lastAdvance).TotalSeconds >= StalledSeconds
                                 && Interlocked.CompareExchange(ref stalledFlag, 1, 0) == 0)
                        {
                            // 【2026-10-24】记下"当时还剩几片"，供上层判断是否该换链。
                            // 收尾阶段（剩 ≤4 片）的停滞 = CDN 把这几片调度到了慢节点，
                            // 换一条直链就换了节点；而反复重试同一链接必然还是它。
                            try
                            {
                                int remainNow = 0;
                                long remainBytes = 0;
                                for (int pi = 0; pi < plan.Parts.Count; pi++)
                                    if (plan.Parts[pi].W < plan.Parts[pi].E - plan.Parts[pi].S + 1)
                                    {
                                        remainNow++;
                                        remainBytes += plan.Parts[pi].E - plan.Parts[pi].S + 1 - plan.Parts[pi].W;
                                    }
                                _lastRemainParts = remainNow;
                                _lastRemainBytes = remainBytes;
                            }
                            catch { }

                            Log?.Invoke(string.Format(
                                "下载停滞: 已 {0} 秒没有任何数据写入，主动中止本任务。" +
                                "若是【收尾阶段】（剩余分片很少，日志里有「收尾阶段」字样）出现：" +
                                "多半是这几个分片被夸克 CDN 调度到了慢节点，" +
                                "【与你的网络无关】—— 直接重试即可，重试会重新分配节点。" +
                                "若是【下载中途】出现：才可能是并发连接数超过了路由器/运营商的会话上限，" +
                                "可把线程数降到 64~128 再试。" +
                                "已下载的部分已写进 .qmeta，重试会自动续传。",
                                (int)(now - lastAdvance).TotalSeconds));
                            AddError("stalled: 网络层疑似阻断，长时间无数据");
                            Interlocked.Exchange(ref cancelled, 1);
                            lastAdvance = now;   // 防止重复触发
                            // 必须真的掐断令牌：否则卡在 ReadAsync 上的 worker
                            // 会一直等到 TCP 超时，界面继续假死。
                            try { watchdog.Cancel(); } catch { }
                        }

                        // ---- 【2026-11-10 改】收尾阶段只做诊断，**不再因慢而中止任务** ----
                        //
                        // 【为什么删掉 crawl 换链】原来这里是「收尾速度低于 16KB/s 且持续 20 秒
                        // → 中止任务 → 换一条新直链 → 自动续传」。用户实测这变成了死循环：
                        //   收尾阶段速度过低已中止（已保留断点，换新直链后自动续传）
                        //   → 分享直链获取失败 / 自动重新解析分享失败
                        //   → 又 收尾阶段速度过低已中止 …
                        // 任务卡在 99.5% 反复中止-换链，永远下不完。
                        //
                        // 【根因有两层】
                        //   ① 换链拿到的是**同一个 CDN、同一批慢节点**，下一轮必然再 crawl；
                        //   ② 判据用的是**绝对速度**（16KB/s）——
                        //      但收尾期剩 200KB、单路 600B/s 是完全正常的状态，
                        //      它只是"还需要几分钟"，不是"坏了"。
                        //
                        // 【现在的做法】
                        //   · 慢 = 交给 TryHelpOtherPart 解决（worker 主动接管慢片的后半段）；
                        //   · 真的完全不动 = 交给上面的停滞看门狗（StalledSeconds，45 秒零字节）；
                        //   · 这里只保留**诊断日志**，方便用户/我判断到底卡在哪。
                        //
                        // 对齐 Gopeed：它根本没有"因慢而杀任务"这种设计，
                        // 靠的是 helpOtherConnection 在同一个任务内消化长尾
                        // （见 internal/protocol/http/asterlink_tail.go）。
                        if (!draining && (pause == null || !pause.IsPaused))
                        {
                            int remainForCrawl = 0;
                            long remainBytesScan = 0;
                            try
                            {
                                for (int pi = 0; pi < plan.Parts.Count; pi++)
                                    if (plan.Parts[pi].W < plan.Parts[pi].E - plan.Parts[pi].S + 1)
                                    {
                                        remainForCrawl++;
                                        remainBytesScan += plan.Parts[pi].E - plan.Parts[pi].S + 1 - plan.Parts[pi].W;
                                    }
                            }
                            catch { remainForCrawl = int.MaxValue; }
                            // 【2026-11-15】每秒刷新剩余字节 —— OnThrottled / 软闸门的
                            // 「收尾豁免」判据读它（见 TailEndgameBytes）。
                            Volatile.Write(ref remainBytesNow, remainBytesScan);

                            // 【2026-11-15 学 Gopeed·tailSample】同时刷新"每片速率采样"：
                            // 记下此刻每片的 W 与时刻，互助判据下一次就能算出最近约 1 秒的
                            // 速率（EstimatePartBps），从而救回"慢但在写"的长尾连接。
                            try
                            {
                                long sampleNow = NowMs();
                                for (int pi = 0; pi < plan.Parts.Count; pi++)
                                {
                                    Volatile.Write(ref partBytesAtSample[pi], Volatile.Read(ref plan.Parts[pi].W));
                                    Volatile.Write(ref partSampleMs[pi], sampleNow);
                                }
                            }
                            catch { }

                            int wkForCrawl = Volatile.Read(ref workerCountBox);
                            int crawlEndgameLimit = Math.Min(PreemptEndgameInflightMax,
                                Math.Max(PreemptEndgameInflight, wkForCrawl / PreemptEndgameDivisor));

                            // ==================== 【诊断日志】====================
                            // 只在"收尾且慢"时输出，每 5 秒最多一行，方便定位问题。
                            if (remainForCrawl > 0
                                && remainForCrawl <= Math.Max(16, crawlEndgameLimit * 2)
                                && speed < CrawlBps * 4)
                            {
                                long diagNowMs = NowMs();
                                if (diagNowMs - lastCrawlDiagMs >= 5000)
                                {
                                    lastCrawlDiagMs = diagNowMs;

                                    var sb = new System.Text.StringBuilder();
                                    int shown = 0;
                                    long remainBytes = 0;
                                    for (int pi = 0; pi < plan.Parts.Count; pi++)
                                    {
                                        var pp = plan.Parts[pi];
                                        long psz = pp.E - pp.S + 1;
                                        long pleft = psz - pp.W;
                                        if (pleft <= 0) continue;
                                        remainBytes += pleft;
                                        if (shown < 6)
                                        {
                                            int owner = -1;
                                            for (int wi = 0; wi < wCurPart.Length; wi++)
                                                if (Volatile.Read(ref wCurPart[wi]) == pi) { owner = wi; break; }
                                            if (sb.Length > 0) sb.Append("；");
                                            sb.AppendFormat("片{0}[{1}/{2} 剩{3} {4}]",
                                                pi, Fmt(pp.W), Fmt(psz), Fmt(pleft),
                                                owner >= 0 ? ("worker#" + owner) : "无worker");
                                            shown++;
                                        }
                                    }

                                    Log?.Invoke(string.Format(
                                        "[诊断·收尾] 剩{0}片/{1} 速度={2}/s 活跃={3}/{4} "
                                        + "stalled={5} | 挂片worker={6} 空闲等活={7} 剩余={8} | {9}",
                                        remainForCrawl, Fmt(remainBytes), Fmt((long)speed),
                                        Volatile.Read(ref activeConns), Volatile.Read(ref workerCountBox),
                                        Volatile.Read(ref stalledFlag),
                                        Volatile.Read(ref claimedWorkers),
                                        Volatile.Read(ref idleWorkers),
                                        Fmt(Volatile.Read(ref remainBytesNow)),
                                        sb.ToString()));
                                }
                            }
                        }

                        if ((now - lastSave).TotalSeconds >= 1.0)
                        {
                            SavePlan(metaPath, plan);
                            lastSave = now;
                        }
                    }
                });

                // ---- 合并线程（仅 mergeMode） ----
                // 目标文件必须"从 0 起连续增长"，播放器才可能边读边播，
                // 所以这里严格按片序合并：第 next 片没合并完，绝不先碰第 next+1 片
                // （否则目标文件会出现空洞，边下边播立刻失效）。
                //
                // 【关键】不等整片下完才合并，而是"分片文件落盘多少就合并多少"。
                // 依据来自真实 CDN 实测：8.89GB 的文件分片是 16MB，而单连接实测只有
                // 几十 KB/s —— 一整片要下好几分钟。若等整片完成才合并，
                // 目标文件会长时间停在 0 字节，"边下边播"形同虚设。
                // 改成按"分片文件在盘上的实际长度"增量追加后，
                // 播放器几秒内就能拿到第一批数据。
                var mergeStop = new CancellationTokenSource();
                long mergedTotal = mergedBytes;
                Task mergeTask = null;

                if (mergeMode)
                {
                    mergeTask = Task.Run(async () =>
                    {
                        // 【资源安全】文件流必须保证释放。
                        // 原代码在 catch 里直接 return，而 finally 里仍无条件 mfs.Dispose()——
                        // 当构造函数抛异常时 mfs 未赋值，那条路径的 Dispose 是空的（甚至编译告警）。
                        // 这里显式声明并置 null，catch 里清空，finally 里判空后释放，
                        // 语义明确且不会漏。
                        FileStream mfs = null;
                        try
                        {
                            // Append 语义在这里是对的：合并线程是"只追加、从不回写"，
                            // 而且目标文件的长度天然就是"已合并的连续前缀"长度
                            // （见 RunSegmentedAsync 里 mergeMode 分支的对账注释）。
                            // FileShare.ReadWrite | FileShare.Delete 让播放器/其它进程能同时打开读取 ——
                            // 这正是"边下边播"得以成立的前提。
                            mfs = new FileStream(dest, FileMode.Append, FileAccess.Write,
                                      FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
                        }
                        catch (Exception ex)
                        {
                            AddError("无法打开目标文件用于合并: " + ex.Message);
                            return;
                        }
                        var mbuf = new byte[1024 * 1024];
                        // 🚨【2026-11-03 修】初值不能直接取 mergedCount / mergedInHead ——
                        //   它们是"按索引"推出来的。虽然循环第一轮就会用区间覆盖重新定位
                        //   （见下），但初值若是个错的索引，`next` 在重新定位前被日志/异常
                        //   引用到就会误导排查。这里统一从"区间覆盖"重新求一次。
                        int next = 0;
                        long inPart = 0;
                        {
                            long t0 = mfs.Length;
                            int p0 = -1;
                            for (int i = 0; i < plan.Parts.Count; i++)
                            {
                                if (plan.Parts[i].S <= t0 && t0 <= plan.Parts[i].E)
                                { p0 = i; break; }
                            }
                            if (p0 >= 0)
                            {
                                next = p0;
                                inPart = t0 - plan.Parts[p0].S;
                            }
                        }
                        // 收到收尾信号后还要连续多少轮"读不到新数据"才真的退出。
                        // 见下面收尾分支的注释 —— 这个宽限期是必须的。
                        int stallRounds = 0;
                        try
                        {
                            while (true)
                            {
                                // 🚨🚨 每轮按"目标文件当前长度落在哪个片区间里"**重新定位**下一片。
                                // 动态窃取（见 SplitLongestPartIfNeeded）会往 plan.Parts **追加**新片 ——
                                // 新片的 idx 排在最后，但它的区间落在被切那片的后半段。若仍按 idx 递增合并，
                                // 就会把"后半段"拼到"前半段"之前，**目标文件直接损坏**（而且是静默损坏）。
                                //
                                // ⛔⛔ 这里原来写的是 `S == target`（严格等号），**那是错的**：
                                // 边下边合时 target 经常落在某一片的**中间** ——
                                // 第一片只落盘 80854 字节就被合并进来，target=80854，而没有任何一片的
                                // S 等于 80854（S 只会是 0、15MB、30MB…）→ `pick < 0` → 合并线程
                                // **静默退出**，之后走到收尾校验才报「合并后目标文件大小不符」。
                                // 实录症状：进度 96~98% 但目标文件不足一片、errors.Count==0、无任何日志、
                                // 两次失败实际值不同、重试无效（续传后 target 仍不匹配，立刻再 break）。
                                //
                                // ✅ 区间覆盖同时满足两头：容忍追加片 + 允许合并进度停在分片中间。
                                long target = mfs.Length;
                                int pick = -1;
                                for (int i = 0; i < plan.Parts.Count; i++)
                                {
                                    if (plan.Parts[i].S <= target && target <= plan.Parts[i].E)
                                    { pick = i; break; }
                                }
                                if (pick < 0)
                                {
                                    // target 落在所有片区之外。正常只有一种情况：已全部合并完（target == total）。
                                    if (target != total)
                                    {
                                        Log?.Invoke(string.Format(
                                            "合并提前退出：目标文件已有 {0} 字节，但没有任何分片覆盖该偏移（期望 {1}）。"
                                            + "未合并的分片已保留，重试会自动续传。", target, total));
                                        // 【2026-12-14 账本校正】静默 break 前把 W 按目标文件真实长度
                                        // 校正回盘，避免虚高 W 让重试以为没缺口（契约 §5②）。
                                        ReconcilePartsAgainstTarget(dest, plan, target, metaPath, partsDir);
                                    }
                                    break;
                                }
                                next = pick;
                                inPart = target - plan.Parts[next].S;   // ← 由覆盖片反推片内偏移

                                long sz = plan.Parts[next].E - plan.Parts[next].S + 1;
                                string pp = PartPath(partsDir, next);

                                // 分片文件当前在盘上有多少字节。worker 是顺序追加写，
                                // 长度单调增长，所以"已落盘长度"始终是该分片的合法前缀 ——
                                // 读它不会读到脏数据，最多只是读到得少一点（缓冲还没落盘）。
                                long onDisk = 0;
                                try
                                {
                                    var pfi = new FileInfo(pp);
                                    if (pfi.Exists) onDisk = pfi.Length;
                                }
                                catch { }
                                if (onDisk > sz) onDisk = sz;

                                // 把"新落盘、还没合并"的那一段追加到目标文件
                                if (onDisk > inPart)
                                {
                                    long copied = 0;
                                    long pending = onDisk - inPart;
                                    try
                                    {
                                        using (var pfs = new FileStream(pp, FileMode.Open, FileAccess.Read,
                                                   FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan))
                                        {
                                            pfs.Seek(inPart, SeekOrigin.Begin);
                                            while (copied < pending)
                                            {
                                                int want = (int)Math.Min(mbuf.Length, pending - copied);
                                                int n = await pfs.ReadAsync(mbuf, 0, want).ConfigureAwait(false);
                                                if (n <= 0) break;
                                                await mfs.WriteAsync(mbuf, 0, n).ConfigureAwait(false);
                                                copied += n;
                                            }
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        AddError("合并分片 " + next + " 失败: " + ex.Message);
                                        return;
                                    }

                                    if (copied > 0)
                                    {
                                        inPart += copied;
                                        mergedTotal += copied;
                                        stallRounds = 0;          // 有进展，宽限期重新计时
                                        Interlocked.Exchange(ref mergedBox[0], mergedTotal);
                                        // 立刻 flush：不 flush 的话数据会滞留在 1MB 缓冲里，
                                        // 播放器迟迟读不到这一段，边下边播会明显滞后。
                                        await mfs.FlushAsync().ConfigureAwait(false);
                                    }
                                    else if (pending > 0)
                                    {
                                        // 打算读 pending 字节却一个都没读到：说明分片文件
                                        // 比 onDisk 报出来的还短。这属于异常状态，必须留痕，
                                        // 否则只会表现为"目标文件莫名短了一截"。
                                        Log?.Invoke(string.Format(
                                            "合并线程: 分片 {0} 读出 0 字节（想读 {1}，盘上 {2}，已合并 {3}）。",
                                            next, pending, onDisk, inPart));
                                        // 【2026-12-14 账本校正】把该片 W 回调为真实已合并量，
                                        // 避免虚高 W 留在 qmeta 让重试跳过缺口（契约 §5②）。
                                        plan.Parts[next].W = inPart;
                                        SavePlan(metaPath, plan);
                                    }
                                }

                                // 整片合并完毕 → 删掉分片文件，把峰值占用压回 1×。
                                // 若留到最后统一删，峰值就会退化成 2×，白白多占一倍空间。
                                if (inPart >= sz)
                                {
                                    // 必须等 worker 关闭文件流（partDone 置位）再删：
                                    // 提前删会让 worker 后续的写入落进一个已删除的文件，数据静默丢失。
                                    if (Volatile.Read(ref partDone[next]) == 0)
                                    {
                                        if (mergeStop.IsCancellationRequested
                                            && ++stallRounds >= MergeStallRounds)
                                        {
                                            Log?.Invoke(string.Format(
                                                "合并线程: 分片 {0} 数据已齐（{1} 字节）但 worker 未置完成标记，收尾退出。",
                                                next, inPart));
                                            break;
                                        }
                                        await Task.Delay(100).ConfigureAwait(false);
                                        continue;
                                    }
                                    stallRounds = 0;
                                    try { File.Delete(pp); } catch { }
                                    // 不再 `next++` / `inPart = 0` ——
                                    // 循环头会按"区间覆盖目标文件当前长度"重新定位下一片。
                                    // 这样即使动态窃取往 plan.Parts 末尾追加了新片（idx 顺序 ≠ 区间顺序），
                                    // 也能正确按偏移继续拼接，不会把后半段拼到前半段之前。
                                    continue;
                                }

                                if (mergeStop.IsCancellationRequested)
                                {
                                    // 【关键】收到收尾信号**不能立刻退出**。
                                    //
                                    // 时机是这样的：worker 写完最后一段后先 Dispose 文件流
                                    // （把缓冲里那几十 KB 真正落到盘上），才置 partDone 并结束。
                                    // 而主线程是在 Task.WhenAll 返回后才取消 mergeStop 的 ——
                                    // 看上去"worker 都结束了"，但合并线程可能正好在
                                    // worker 落盘之前读到过旧的、偏小的文件长度，
                                    // 此时若直接退出，这一片剩下的数据就永远留在分片文件里，
                                    // 目标文件短一截，任务却报"大小不符"，用户一脸茫然。
                                    //
                                    // 所以这里要求**连续若干轮都读不到新数据**才认定确实没得合并了。
                                    // 正常情况下这个宽限期根本不会用到（分片都已就绪，直接排空）。
                                    if (++stallRounds >= MergeStallRounds)
                                    {
                                        Log?.Invoke(string.Format(
                                            "合并线程: 收尾退出，停在分片 {0}/{1}（该片已合并 {2}/{3} 字节，盘上 {4}）。剩余分片留给续传。",
                                            next, plan.Parts.Count, inPart, sz, onDisk));
                                        break;
                                    }
                                }
                                else
                                {
                                    stallRounds = 0;      // 还没到收尾阶段，只是暂时没数据，不算停滞
                                }

                                await Task.Delay(100).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            AddError("合并线程异常: " + ex.GetType().Name + ": " + ex.Message);
                        }
                        finally
                        {
                            try { if (mfs != null) mfs.Dispose(); } catch { }
                        }
                    });
                }

                // 真实并发 = min(用户设的线程数, 分片数, 物理天花板)。
                // 用户设的档位是"意图"，实际能开多少受物理约束。
                int requested = Math.Min(_threads, plan.Parts.Count);
                int workerCount = Math.Min(requested, MaxRealConcurrency);
                Volatile.Write(ref workerCountBox, workerCount);
                // 桥接给主循环：它要用"实际并发"算收尾上限（见 _lastWorkerCount 注释）。
                _lastWorkerCount = workerCount;

                if (_threads > MaxRealConcurrency)
                {
                    Log?.Invoke(string.Format(
                        "并发已限幅: 你选择 {0} 路，实际并发 {1} 路（安全上限）。" +
                        "超过此值会打爆本机网络栈与路由器会话表，反而导致整体卡死，故不再往上开。",
                        _threads, workerCount));
                }

                // ---- 限流制动 ----
                // 连接开得多有利于跑满带宽，但也更容易把服务端惹毛（429/503）。
                // 这里做一个"自动缩缸"：一旦观察到限流类错误，就把并发闸门收窄，
                // 避免重试风暴把配额彻底耗光。
                var gate = new SemaphoreSlim(workerCount);
                int throttleHits = 0;
                // 【2026-10-24 修】软并发目标（从原版补回）。
                //
                // 二开版原来在这里用 `gateLimit` + `gate.Wait(0)` 去**偷信号量票**，
                // 有两个硬伤（原版注释里已经写明，二开版把这段丢了）：
                //   ① 稳态下 workerCount 张票**全在 worker 手里**，Wait(0) 一张也偷不到
                //      ⇒ "收窄"是假的、日志在骗人；
                //   ② 偶尔偷到的票**不还**，而恢复只有 +1 路/30 秒
                //      ⇒ 票泄漏不可逆，长期反而把并发越压越低 ——
                //      这正是用户看到的「设置 64、实际只开起几路」。
                // 现在只改一个软目标，由 worker 在**领片前**自查执行：
                // 不碰信号量、不持锁阻塞、收放完全对称，而且只影响"新开连接"，
                // **不掐断正在跑的连接**。
                int concurrencyTarget = workerCount;
                // 正在持有分片的 worker 数（软闸门据此判断"在飞是否已达目标"）。
                int activeWorkers = 0;
                // 收窄下限：最多收窄到这里（避免把并发压到个位数反而更慢）。
                // 【2026-10-24】二开版原来是 Math.Max(4, gateLimit*0.7) —— 会一路塌到 4 路，
                // 且没有去抖，一波风控就能把 64 路砸成 4 路。改回原版的下限 32。
                int throttleFloor = Math.Min(32, workerCount);
                object gateLock = new object();
                // 最近一次被限流的时刻（TickCount）。用于"限流平息后把并发放回去"。
                long lastThrottleMs = Environment.TickCount;
                // 连续多久没再被限流就往上加 1 路。取得比较长（30 秒 ≈ 6 个采样轮）
                // 是有意的：放回去太急会立刻又被限流，来回抖比一直低并发更糟。
                const int GateRecoverQuietMs = 30000;
                // 一波风控会同时打回很多个 429/503（几百路并发下尤其明显）。
                // 若每个 429 都收窄一次，闸门会在几百毫秒内从满档坍塌到下限。
                // 这里把"收窄动作"限速为最多每 15 秒一次；收窄力度仍是 -30%。
                // （"最近限流时刻"照常每次刷新，所以回升逻辑不会被去抖影响。）
                const int ThrottleNarrowDebounceMs = 15000;
                long lastNarrowMs = 0;

                // ---- 限流平息 → 把并发放回去 ----
                // 【2026-10-04 用户反馈】「为什么文件下到最后越来越慢」。
                // 原来 OnThrottled() 是**只缩不放**的：每次被 429/503 砍掉 30%，
                // 然后**整个任务余下时间就一直是那个低并发** ——
                // 于是"前段飞快、后段龟速"，看起来就是越下越慢且再也快不起来。
                // 缩缸本身是对的（避免重试风暴），但缺了对称的那一半，这里补上。
                // （必须单独起任务：PreemptSlowChunks 定义在 gate 声明之前，作用域拿不到。）
                var gateRecoverTask = Task.Run(async () =>
                {
                    while (!cancelToken.IsCancellationRequested)
                    {
                        try { await Task.Delay(GateRecoverQuietMs, cancelToken).ConfigureAwait(false); }
                        catch { return; }

                        lock (gateLock)
                        {
                            if (concurrencyTarget < workerCount
                                && Environment.TickCount - lastThrottleMs >= GateRecoverQuietMs)
                            {
                                concurrencyTarget++;   // 软目标 +1，不需要碰信号量
                                lastThrottleMs = Environment.TickCount;   // 重新计时
                                Log?.Invoke("限流已平息，下载并发回升到 " + concurrencyTarget
                                    + " 路（上限 " + workerCount + " 路）。");
                            }
                        }
                    }
                }, cancelToken);

                void OnThrottled()
                {
                    // 【2026-11-15 学 Gopeed·取消全局并发收窄】
                    // 用户实测：「新任务还是没有跑满 256 连接，而且现在有时候连接数还会减小」。
                    // 减小就是这里造成的：CDN 报一次 429/503 就把全局并发砍 30%，
                    // 而恢复是 30 秒才 +1 路（GateRecoverQuietMs）—— 于是 256 会一路
                    // 缩到 179 → 125 → …… 再也回不满。
                    //
                    // 【Gopeed 怎么做的】它的 effectiveConnections() 只按文件大小收敛
                    //（每路至少 256KB / 夸克 64KB），**没有任何"被限流就全局降并发"的逻辑**；
                    // 429/503 交给每条连接自己的重试（retries 参数）消化。
                    // 对齐之后：连接数只由文件大小与用户设置决定，不会被限流悄悄吃掉。
                    //
                    // 保留计数与日志：用户仍能看到"服务端在限流"这一事实，
                    // 但不再因此降并发（降并发只会让速度更差，风控该拒还是拒）。
                    lock (gateLock)
                    {
                        throttleHits++;
                        lastThrottleMs = Environment.TickCount;
                    }
                    Log?.Invoke(string.Format(
                        "检测到服务端限流（第 {0} 次），已按 Gopeed 的做法交给各连接自行退避重试 —— "
                        + "不再降低全局并发（保持 {1} 路），以免速度被自己砍掉。",
                        throttleHits, Volatile.Read(ref concurrencyTarget)));
                }

                var workers = new Task[workerCount];

                /// <summary>
                /// 是否**所有分片都已下完**（用于判断 worker 该不该退出）。
                ///
                /// <para>【2026-10-25 新增】原来 worker 只看"队列空了"就退出，
                /// 但队列空 ≠ 活干完（见 worker 循环里那段长注释）。这里给一个
                /// 真正的完成判据：逐片比较已写字节与片长。</para>
                /// <para>代价：O(片数) 遍历，而片数上限 16384、且只在线程找不到活时才调，
                /// 不是热路径，可以接受。</para>
                /// </summary>
                bool AllPartsDone()
                {
                    try
                    {
                        for (int i = 0; i < plan.Parts.Count; i++)
                        {
                            // 【2026-11-15】放弃的片不参与完成判定 —— 否则它永远"没下完"，
                            // worker 会一直等到 60 秒 idle 上限才退，任务也永远收不了尾。
                            if (abandonedParts.ContainsKey(i)) continue;
                            var p = plan.Parts[i];
                            if (p.W < p.E - p.S + 1) return false;
                        }
                        return true;
                    }
                    catch { return true; }   // 读不到就认为完成，避免 worker 永久悬挂
                }

                // 【2026-11-15】分批闸门已按用户要求取消（见 worker 启动处注释）。
                // SlowStartGate 类定义保留在文件里（历史实现，注释说明了它解决什么），
                // 但不再实例化 —— 一次性拉起全部连接。
                for (int w = 0; w < workerCount; w++)
                {
                    int workerNo = w;
                    workers[w] = Task.Run(async () =>
                    {
                        // 读缓冲按实际并发反推，把总内存钉在一个可接受的范围（约 64MB）。
                        // 并发越高，单条连接分到的缓冲越小——因为此时吞吐的瓶颈在
                        // 网络和磁盘的并发调度，而不是单连接的窗口大小。
                        int bufSize = Math.Max(64 * 1024,
                            Math.Min(QuarkConstants.DownloadChunk, 64 * 1024 * 1024 / Math.Max(1, workerCount)));
                        var buf = new byte[bufSize];

                        // 本 worker 是否已经拿到过首个响应。
                        // 拿到就意味着 TCP+TLS 握手完成 —— 那一刻通知分批闸门放行下一批。
                        bool firstResponseSeen = false;

                        // 【2026-11-09 新增】本 worker 上次观察到的全局已完成字节数。
                        // 用于区分"我自己暂时没活"（不该退出）与"整个任务真的停滞"（该交给看门狗）。
                        // 只看自己的等待时长会误判：收尾期 78 条 worker 都在等、但剩下那 1 条在正常跑，
                        // 此时它们不该集体退出（见下面等待循环的长注释）。
                        long lastSeenDone = Interlocked.Read(ref done);

                        // ==================== 【2026-11-15 用户实测要求：取消慢启动】====================
                        // 用户原话：「一开始 线程数 没有展示 但是有下载速度；还有线程数是慢慢增加的
                        // 但是原版 是可以一下子有512线程的 参考一下，修复」。
                        //
                        // 原先这里有两道"温柔起跑"：
                        //   ① 冷启动错峰：512 路把首请求摊到 6 秒里陆续发起；
                        //   ② SlowStartGate 分批闸门：每批等前一批一半连接就绪（或 3 秒超时）。
                        // 它们的设计初衷是防"首连风暴"（几百个 TLS 握手挤在一起、更容易触发
                        // 服务端限流）。但实测体验是"连接数慢慢爬"，用户明确要求对齐原版行为：
                        // **一次性拉起全部连接**。
                        //
                        // 现在直接满并发齐发。若日后真遇到路由器 NAT 表被打爆（表现为大量
                        // 连接超时/失败），再按需加回一个**很轻**的错峰（每路 1~2ms 量级），
                        // 而不是现在这种 6 秒铺开 + 分批等待。
                        // ==========================================================================

                        while (true)
                        {
                            // 先吃「边下边播」指定的优先分片，再按普通顺序领片。
                            // 同一片可能同时还在普通队列里，claimed 保证只下一次。
                            int idx;
                            bool fromBoost = boostQueue.TryDequeue(out idx);

                            // ==================== 【2026-10-25 关键修复】====================
                            // 「快下完时连接数骤降、速度掉到几 KB/s」的真正根因。
                            //
                            // 【用户实测】887MB 的 exe 下到 96.3%（剩 30MB）时，
                            // 连接从 251/256 掉到 **62/256**、速度只剩 5.73 KB/s。
                            // 查 qmeta：**64 个分片未完成，片大小都正常（1MB），
                            // 剩余总量 30MB** —— 说明活是够的，是**没人去干**。
                            //
                            // 【根因】这里原来是：
                            //     if (!fromBoost && !queue.TryDequeue(out idx)) break;
                            // 队列一空 worker 就**永久退出**。收尾阶段的连锁反应：
                            //   ① 剩 64 片 → 前 64 个 worker 各领一片，队列空；
                            //   ② 其余 192 个 worker 立刻 break 回家，**再也不回来**；
                            //   ③ 那 64 片里只要有几片慢/被抢占重新入队，
                            //      **没有任何 worker 会去接**（回家的不会回来）；
                            //   ④ 于是并发从 256 塌到 62，再塌到个位数，速度归零。
                            // 这不是"服务端限速"，是客户端自己把工人全遣散了。
                            //
                            // 【修法】队列空不再等于"活干完了"，而是"暂时没活"：
                            //   · 只要**还有分片没下完**（其它 worker 手上还有活，或
                            //     稍后会被抢占/切分放回来），就短暂等待后重试；
                            //   · 只有真的**全部完成**、或已被取消，才退出。
                            // 等待用 200ms 轮询：开销可忽略（只是读个计数器），
                            // 却能把"收尾阶段并发塌缩"这个顽疾从根上治掉。
                            //
                            // ⚠️ 必须有退出条件，否则 worker 会永久悬挂：
                            //   ① 全部完成 → 退出；
                            //   ② 外部取消 → 退出；
                            //   ③ 长时间（>60s）既没片可领、进度也不动 → 退出，
                            //      把判断交给看门狗（它会给出"停滞"结论并换链）。
                            if (!fromBoost && !queue.TryDequeue(out idx))
                            {
                                if (AllPartsDone())
                                    break;      // 真的全下完了，正常收工

                                // 等到有活、或确实没指望了
                                //
                                // 【2026-11-09 修·关键】这里原来等 60 秒没活就 `break` ——
                                // **worker 永久退出，再也不回来**。
                                //
                                // 用户实测截图（29.33MB 文件、99.3%、剩约 200KB）：
                                // 显示 **1/79 连接、8 B/s**。那 78 条不是"没活干在等"，
                                // 是**已经退出了**——它们在更早的时刻各自空转了 60 秒。
                                //
                                // 于是形成死锁式局面：
                                //   ① 收尾期只剩 1 片在下，队列空；
                                //   ② 其余 worker 空转 60s → 全部 break 退出；
                                //   ③ 那 1 片以 8 B/s 磨，即使让片逻辑切出新片，
                                //      **也没有任何 worker 还在**，切了也没人领。
                                // 这就是"尾部掉速修了几次都还在"的根本原因 ——
                                // 不是切分算法不够好，是**干活的人已经走光了**。
                                //
                                // 【修法】只要还有分片没下完，就让 worker **一直等下去**
                                // （200ms 轮询，开销只是读两个计数器）。真正的退出条件有三个：
                                //   · AllPartsDone()  → 真的全下完了
                                //   · 外部取消        → 用户不要了
                                //   · 全局停滞        → 交给看门狗判定（它会换链或报停滞）
                                // 绝不因为"这一小会儿没活"就遣散工人。
                                int idleWaitMs = 0;
                                bool gotWork = false;
                                // 【2026-11-15 诊断】空闲等活的 worker 数 —— 收尾监控里
                                // 「活跃=0/256」时最想知道的数字：多少人活着在等、多少人卡在片上。
                                Interlocked.Increment(ref idleWorkers);
                                try
                                {
                                while (true)
                                {
                                    if (cancelToken.IsCancellationRequested) return;
                                    if (AllPartsDone()) break;

                                    if (queue.TryDequeue(out idx)) { gotWork = true; break; }
                                    if (boostQueue.TryDequeue(out idx)) { gotWork = true; fromBoost = true; break; }

                                    // ============ 【2026-11-10 新增·互助】============
                                    // 队列空了，但还有分片没下完 —— 说明那些片都被人"攥在手里"。
                                    // 此时**不要干等**，主动去接管一个慢片的剩余部分。
                                    //
                                    // 这就是 Gopeed 的核心机制（fetcher.go:735 helpOtherConnection）：
                                    // worker 干完自己的活不退出，而是把别人剩余区间切一半过来自己下。
                                    // 效果：收尾期不会出现「3 片各剩 186KB，却只有 3 路在跑」。
                                    //
                                    // 为什么不放在上面的"领片"分支里：那里是热路径（每片一次），
                                    // 而这里只在"队列空"时进，频率天然受限，开销可忽略。
                                    try
                                    {
                                        if (TryHelpOtherPart(plan, queue, splitLock,
                                                workerNo, workerCount, partCapacity, partLastWriteMs,
                                                abandonedParts, partBytesAtSample, partSampleMs))
                                        {
                                            // 已接管一个新片并已入队 → 立刻回去领它
                                            continue;
                                        }
                                    }
                                    catch { /* 互助失败绝不影响下载 */ }
                                    // ==================================================

                                    // 安全阀：如果整个任务已经很久没有任何字节进展，
                                    // 说明真的卡死了（不是"暂时没活"），交给看门狗。
                                    // 判据用 done 的单调值 + 时间，而不是"我自己等了多久"。
                                    long progressedNow = Interlocked.Read(ref done);
                                    if (progressedNow != lastSeenDone)
                                    {
                                        lastSeenDone = progressedNow;
                                        idleWaitMs = 0;          // 有全局进展 → 重新计时
                                    }
                                    else
                                    {
                                        idleWaitMs += 200;
                                        if (idleWaitMs >= WorkerIdleGiveUpMs) break;   // 全任务真停滞
                                    }

                                    try { await Task.Delay(200, cancelToken).ConfigureAwait(false); }
                                    catch (OperationCanceledException) { return; }
                                }
                                }
                                finally
                                {
                                    Interlocked.Decrement(ref idleWorkers);
                                }

                                if (!gotWork)
                                {
                                    // 走到这里只有两种可能：真的完成了，或全任务停滞（交给看门狗）。
                                    break;
                                }
                            }
                            // =================================================================

                            if (Interlocked.CompareExchange(ref claimed[idx], 1, 0) != 0)
                                continue;

                            // ---- 软并发闸门（2026-10-24 从原版补回）----
                            // 限流缩缸只改 concurrencyTarget，真正"少开连接"靠这里：
                            // 在飞 worker 数已达目标时，本 worker 先等一下再领片。
                            // 好处：收放对称、不碰信号量、**不掐断正在跑的连接**。
                            // 【2026-11-15】收尾（剩余 ≤16MB）直接放行：此时就算 CDN
                            // 限流，也应该用满连接冲完最后一小段，而不是把 57 个片
                            // 交给 1~2 路慢慢磨（用户实测的「换链后连接只有一两个」）。
                            while (true)
                            {
                                if (Volatile.Read(ref remainBytesNow) <= TailEndgameBytes) break;
                                int softTarget = Volatile.Read(ref concurrencyTarget);
                                if (Volatile.Read(ref activeWorkers) < softTarget) break;
                                try { await Task.Delay(50, cancelToken).ConfigureAwait(false); }
                                catch (OperationCanceledException) { return; }
                            }
                            Interlocked.Increment(ref activeWorkers);
                            Interlocked.Increment(ref claimedWorkers);   // 【2026-11-15 诊断】挂片 worker 数

                            await gate.WaitAsync(cancelToken).ConfigureAwait(false);
                            bool gateTaken = true;
                            // 片级取消源：抢占只掐这一片，不牵连全局取消语义。
                            CancellationTokenSource pcts = null;
                            try
                            {
                                var part = plan.Parts[idx];

                                // ---- 动态窃取（2026-10-24 从原版补回）----
                                //
                                // 【为什么必须有】用户实测「256 并发只跑出 49 路、总速度几百 KB/s，
                                // 而原版基本能跑满」。逐字对比发现原版有这套机制，二开版**整个删掉了**
                                // （代码删了、只在合并线程留了一句注释，连方法名都不存在）。
                                //
                                // 【它解决什么】"尾部塌缩"：分片数多于并发数时，先前每个 worker
                                // 领一片大的；跑到后面队列快见底，只剩几条连接在磨最后几个大片，
                                // 总速度必然崩。做法是把自己手里这条**还没开始下**的大片切一半
                                // 放回队列，让更多连接参与 —— 于是并发数能一直维持在高位。
                                //
                                // ⚠️ 刻意**不掐断正在下载的连接**（那种做法要处理
                                //    「改边界 vs worker 正读 part.E」的竞态），
                                //    此刻 worker 刚领到片、还没开始下，天然无竞态。
                                //
                                // ⚠️ 追加的新片 idx 排在数组末尾，区间却落在被切那片的后半段。
                                //    合并线程已改成"按区间覆盖定位下一片"（见那里的注释），
                                //    所以 idx 顺序不再等于区间顺序也不会拼错。
                                if (queue.Count < workerCount / 2 && plan.Parts.Count < partCapacity)
                                {
                                    long remainHere = (part.E - part.S + 1) - part.W;

                                    // 【2026-10-25 修：切分门槛必须按**实际片大小**自适应】
                                    //
                                    // 【用户实测】887MB 的 exe 收尾时 64 片未完成、
                                    // 每片 1,048,878 字节，并发却只有 62 路、5.73 KB/s。
                                    // 明明还有活、还有空闲 worker，为什么切不动？
                                    //
                                    // 原判据是 `remainHere >= 2 * MinStealBytes`，
                                    // 而 MinStealBytes 固定 512KB → 门槛 **1,048,576**。
                                    // 片大小恰好是 1,048,878 —— 只多 302 字节！
                                    // 也就是说：**只有完全没开始下（W==0）的片才勉强够切**，
                                    // 只要下过一点点就永远切不动 → 动态窃取在收尾阶段
                                    // 完全失效，剩下几个大片只能靠少数连接慢慢磨。
                                    //
                                    // 修法：门槛跟着"本任务单片均值"走，只要求切出来的
                                    // 两半各自还有意义（至少 64KB），并保留 MinStealBytes
                                    // 作为上限，避免极小的片被无限切碎。
                                    long avgPartBytes = total / Math.Max(1, plan.Parts.Count);
                                    long stealFloor = Math.Max(64L * 1024, avgPartBytes / 2);
                                    if (stealFloor > 2 * MinStealBytes) stealFloor = 2 * MinStealBytes;

                                    // ---- 【2026-10-31 尾部收缩】----
                                    //
                                    // 先算"此刻还差多少字节没下完"（全任务口径），
                                    // 用它判断是不是已经进入"路多片少"的收尾形态。
                                    //
                                    // ⚠️ 不能只看 queue.Count：动态窃取把片追加进队列后
                                    //    queue 会短暂变长，但那不代表"活够分"。
                                    //    真正的判据是"剩余字节 / 在飞路数" ——
                                    //    每路不足 1MB 时，再怎么按整片发牌都会空转。
                                    long remainTotal = 0;
                                    for (int pi = 0; pi < plan.Parts.Count; pi++)
                                    {
                                        var pp = plan.Parts[pi];
                                        long left = (pp.E - pp.S + 1) - Volatile.Read(ref pp.W);
                                        if (left > 0) remainTotal += left;
                                    }

                                    int inflightNow = Math.Max(1, workerCount);
                                    bool tailShrink = remainTotal > 0
                                        && remainTotal < inflightNow * TailShrinkPerWorkerBytes;

                                    // 尾部收缩时，把这一片**均分给剩余的在飞连接**，
                                    // 而不是只切一半。目标：每条连接都有活干。
                                    if (tailShrink)
                                    {
                                        // 还差多少条"空转连接"需要喂：
                                        // 用剩余字节 / 期望片大小估算，至少切 2 份。
                                        long wantSlice = Math.Max(TailShrinkMinBytes,
                                                                  remainTotal / inflightNow);
                                        // 【2026-11-21 修·关键】切片数上限原来硬编码 64 —— 对 256 连接
                                        // 意味着最多只有 64 条能被喂到活，其余 192 条继续空转，
                                        // 连接数在这里**结构性**掉到 1/4，正是"断档下降"的一处来源。
                                        // 改成跟随在飞连接数（对齐 YunX 的"平分给全部连接"与
                                        // Gopeed 的"每条连接各拿一块"），只保留一个防爆上限。
                                        int maxSlices = Math.Min(inflightNow, 512);
                                        int slices = (int)Math.Min(maxSlices, Math.Max(2, remainHere / wantSlice));
                                        long sliceBytes = remainHere / slices;

                                        if (sliceBytes >= TailShrinkMinBytes)
                                        {
                                            // 自己留第一份，其余追加进队列。
                                            // 只改 E 与追加新片，**不动任何已有的 W** →
                                            // 断点续传元数据天然兼容（见常量处的说明）。
                                            long cutAt = part.S + part.W;      // 从已写位置开始切
                                            long endNow = part.E;
                                            part.E = cutAt + sliceBytes - 1;
                                            lock (splitLock)
                                            {
                                                for (int k = 1; k < slices; k++)
                                                {
                                                    long s2 = cutAt + k * sliceBytes;
                                                    long e2 = (k == slices - 1)
                                                        ? endNow
                                                        : s2 + sliceBytes - 1;
                                                    if (s2 > endNow) break;
                                                    plan.Parts.Add(new PartPlan { S = s2, E = Math.Min(e2, endNow), W = 0 });
                                                    queue.Enqueue(plan.Parts.Count - 1);
                                                }
                                            }
                                            Interlocked.Increment(ref splitCount);
                                            Interlocked.Add(ref tailShrinkCount, slices - 1);
                                        }
                                    }
                                    else if (remainHere >= stealFloor)
                                    {
                                        long mid = part.S + part.W + remainHere / 2;
                                        long oldEnd = part.E;
                                        part.E = mid - 1;          // 自己留前半
                                        lock (splitLock)
                                        {
                                            plan.Parts.Add(new PartPlan { S = mid, E = oldEnd, W = 0 });
                                            queue.Enqueue(plan.Parts.Count - 1);
                                        }
                                        Interlocked.Increment(ref splitCount);
                                    }
                                }

                                long segSize = part.E - part.S + 1;
                                if (part.W >= segSize)
                                {
                                    // 该分片在磁盘上已经完整（续传时很常见）。
                                    // 这里必须补一次完成标记：合并线程要等到它才敢删分片文件，
                                    // 漏掉就是双方永久互相等待（实测到的死锁）。
                                    if (mergeMode)
                                        Volatile.Write(ref partDone[idx], 1);
                                    continue;
                                }

                                // ---- 登记本片，供看门狗采样瞬时速度 ----
                                pcts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
                                Volatile.Write(ref wCts[workerNo], pcts);
                                Volatile.Write(ref wCurPart[workerNo], idx);
                                Volatile.Write(ref wStart[workerNo], NowMs());
                                Volatile.Write(ref wLastTick[workerNo], NowMs());
                                Volatile.Write(ref wLastW[workerNo], part.W);
                                Volatile.Write(ref wLastIdx[workerNo], idx);

                                // 单个分片独立重试：网络抖动不应该让整个任务失败。
                                // 指数退避 + 抖动，最多 MaxSegmentRetries 次。
                                string lastErr = null;
                                // 【2026-11-09 新增】本片是否刚被"让片"处理过。
                                // 让片会掐断本连接并把剩余部分切出去，此时 catch 分支
                                // 不应再把本片塞回队列（见 catch 里的说明）。
                                bool yieldedSelf = false;
                                // 片内所有 I/O 走 partToken：看门狗抢占时只掐这一片，
                                // 不影响其他 worker，也不污染全局取消语义。
                                var partToken = pcts.Token;
                                // 【2026-11-15 二次修正·作用域 bug】"本片已掐断重连次数"必须
                                // **跨 attempt 累积**（声明在 attempt 循环之外）。
                                // 原来它声明在循环体内 → 每次重试归零 → "每片最多掐断 3 次"
                                // 完全失效，于是一条慢连接会反复掐断、把 MaxSegmentRetries
                                // 的 4 次重试预算全耗尽 → 片被判失败 → 用户看到「下载失败」
                                // 而进度明明已经 72.7%。
                                int slowReconnects = 0;
                                for (int attempt = 0; attempt <= MaxSegmentRetries; attempt++)
                                {
                                    // 暂停中不要发起新请求：恢复后直接从这一行继续往下走。
                                    if (pause != null)
                                        await pause.WaitIfPausedAsync(cancelToken).ConfigureAwait(false);

                                    // 【2026-11-10 晚】每次 attempt（= 每次新建连接）都重置慢读计数。
                                    // 重试的意义就是"换一条连接"，新连接有自己的表现，
                                    // 不能把上一条的烂账记在它头上。
                                    int slowReadStrikes = 0;
                                    // 【2026-11-15 二次修正】本次 attempt 的"累计速率窗口"起点。
                                    // 慢读判据改成用 attempt 的平均速率（累计字节/累计耗时），
                                    // 而不是单次 ReadAsync 的瞬时值 —— 后者会被 TCP 分段
                                    //（一次只回 4096 字节）严重低估，导致 7KB/s 的正常连接被误判成慢。
                                    long attemptStartMs = NowMs();
                                    long attemptStartWritten = part.W;

                                    if (attempt > 0)
                                    {
                                        double delayMs = 500.0 * Math.Pow(2.0, attempt - 1);
                                        delayMs *= 0.6 + Rng.NextDouble() * 0.8;   // 抖动
                                        try
                                        {
                                            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), partToken).ConfigureAwait(false);
                                        }
                                        catch (OperationCanceledException)
                                            when (partToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
                                        {
                                            // 【2026-10-06 修】退避等待期间被「慢连接抢占」——
                                            // 必须与下面 I/O 路径那个 catch 同样处理：这一片回队列、
                                            // 由别的 worker 接着下，**不计失败、不退避**（照云析的设计保证）。
                                            //
                                            // 🚨 原来这里【没有这个守卫】，抢占会被当成"任务中断"（cancelled=1）
                                            //    → **整个任务被判失败**。而收尾阶段恰恰是最容易撞上的：
                                            //      ① endgame 时抢占"放宽年龄与剩余门槛"，触发更频繁；
                                            //      ② 尾部在飞的就是反复重试的慢片；
                                            //      ③ 重试越多 → 越可能正处于退避等待中。
                                            //    三者叠加 → 用户反馈的「下载到最后就停」（停在 99%）。
                                            // 回普通队列前释放认领，否则这一片会永远没人敢接
                                            Interlocked.Exchange(ref claimed[idx], 0);
                                            queue.Enqueue(idx);
                                            Interlocked.Increment(ref preemptedCount);
                                            // 这片是"被抢占"不是"失败"：lastErr 是整片循环共享的局部变量，
                                            // 不清掉的话循环外那句 `if (lastErr != null) AddError(...)`
                                            // 会把已经过期的错误记成终态。
                                            lastErr = null;
                                            break;   // 跳出 attempt 循环，回去领下一片
                                        }
                                        catch (OperationCanceledException)
                                        {
                                            Interlocked.Exchange(ref cancelled, 1);
                                            // 只有外部令牌被取消才算"用户取消"；
                                            // 看门狗取消不该清掉半成品（它另有 stalledFlag 分支）
                                            if (cancel.IsCancellationRequested)
                                                Interlocked.Exchange(ref userCancelled, 1);
                                            return;
                                        }
                                    }

                                    long written = part.W;
                                    // 【2026-11-09 修】用实时边界判断，而非领片时冻结的 segSize
                                    // （让片可能已经把 part.E 收缩到 written 之前）。
                                    if (written >= (part.E - part.S + 1))
                                        break;
                                    long reqStart = part.S + written;

                                    var h = new Dictionary<string, string>(headers)
                                    {
                                        // ⚠️ 这里用**发请求这一刻**的 part.E。之后若让片把它改小，
                                        //    响应仍会按这个旧范围送到底 —— 由下面写入循环的
                                        //    "实时边界截断"负责丢弃超出部分。
                                        ["Range"] = "bytes=" + reqStart + "-" + part.E,
                                    };

                                    bool fatal = false;   // true 表示重试无意义（取消/服务器不支持 Range）

                                    // 本次尝试专用的 I/O 令牌。
                                    //
                                    // 【2026-10-24 修：暂停不再掐断连接】
                                    //
                                    // 二开版原来把 pause.AbortToken 链进来，暂停瞬间 Cancel 掉
                                    // 所有在途 ReadAsync → **256 条 TCP 连接全部作废**。
                                    // 恢复时它们要全部重新建连 + TLS 握手（实测 3~6 秒，
                                    // 而且新连接又要走一遍慢启动），用户看到的就是
                                    // 「暂停后再开始，又要重新开始连接」，速度从 0 爬很久。
                                    //
                                    // 原版**没有** AbortToken（对比确认：原版 0 处引用），
                                    // 暂停只靠下面的 pause.WaitIfPausedAsync 卡在读取之前，
                                    // 连接一直保活，恢复后从断点继续读 —— 几乎立刻满速。
                                    //
                                    // 保留 AbortToken 的唯一好处是"暂停响应更快"，但：
                                    //   · 读盘/读网是流式的，每次循环开头都检查暂停（见下面 2 处
                                    //     WaitIfPausedAsync），最多多读一个缓冲区（64KB）就会停；
                                    //   · 而代价是全部连接重建。
                                    // 所以这里只在**取消**（不是暂停）时掐断，暂停时保持连接。
                                    CancellationTokenSource ioCts = null;
                                    CancellationToken ioTok = partToken;
                                    if (pause != null)
                                    {
                                        // 仍然建一个链式源，但**不**把 AbortToken 放进去。
                                        // 保留这个变量是为了让 finally 里的 Dispose 逻辑不变。
                                        ioCts = CancellationTokenSource.CreateLinkedTokenSource(partToken);
                                        ioTok = ioCts.Token;
                                    }

                                    try
                                    {
                                        // ==================== 【2026-11-15 统计口径修正】====================
                                        // 「活跃连接」从**发请求之前**就开始计（含 TLS 握手、等响应头、
                                        // 读数据），而不是只在"读响应体"时才算。
                                        //
                                        // 【为什么】用户实测截图「109/256 连接」以为没跑满 ——
                                        // 其实 256 路都在工作，只是建连阶段（实测 1~4 秒）原来完全
                                        // 不计入：老口径下 256 路同时建连时这个数字会掉到一半以下。
                                        // 手机端 Gopeed 显示的是"已建立的连接数"，语义与此一致。
                                        // Decrement 在本次 attempt 的 finally 里配对（见下方 finally）。
                                        Interlocked.Increment(ref activeConns);
                                        // 【2026-10-25】从盒子取当前直链：
                                        // 后台预取任务换链后，这里自然读到新链。
                                        string curUrl = linkBox.Url;
                                        using (var req = BuildRequest(HttpMethod.Get, curUrl, h))
                                        using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ioTok).ConfigureAwait(false))
                                        {
                                            int code = (int)resp.StatusCode;
                                            // 【2026-11-15】分批闸门已取消，这里不再需要就绪信号。
                                            // （firstResponseSeen 变量保留仅用于将来可能的轻量错峰改造）
                                            if (!firstResponseSeen && (code == 200 || code == 206))
                                                firstResponseSeen = true;
                                            if (code == 200 && !(reqStart == 0 && part.E >= total - 1))
                                            {
                                                // 服务器忽略 Range（且不是整文件单段）→ 交给单线程处理
                                                Interlocked.Exchange(ref cancelled, 1);
                                                AddError("range-not-supported");
                                                return;                                            }
                                            if (code != 200 && code != 206)
                                            {
                                                // 5xx / 429 值得重试，其余 4xx 重试无意义
                                                lastErr = "HTTP " + code + " " + resp.ReasonPhrase
                                                    + (code == 412 ? "（直链签名已过期）" : "");

                                                // 【2026-10-24 关键修复】签名过期必须**立刻收兵**，
                                                // 不能只让当前 worker break 掉。
                                                //
                                                // 【为什么这是根因】夸克直链带时效签名，过期后
                                                // 整条链上的**所有**请求都返回 401/403/412。
                                                // 原来的行为：
                                                //   ① 本 worker `fatal=true; break;` → 退出重试循环
                                                //   ② 走到循环外 `AddError(lastErr); return;` → 该 worker 结束
                                                //   ③ 其余 worker 各自同样失败退出
                                                //   ④ **全部** worker 退出后，主循环才看到 msg 去换链
                                                // 这不仅浪费了 4 次退避重试（每次 500ms×2^n，共约 7 秒），
                                                // 更致命的是：每个 worker 都已 `return`（不再领片），
                                                // 若此时剩余分片很少（实测只剩 1 片 97KB），
                                                // 就会出现「1/102 连接、0 B/s」卡死 —— 用户反馈的正是这个。
                                                //
                                                // 现在的做法：置 cancelled + 掐断 watchdog，
                                                // 让**所有** worker 立刻停下，主循环马上拿到 msg 去换链。
                                                // 分片进度全在 .qmeta 里，换链后从断点续传，一字节不重下。
                                                if (IsSignatureExpired(lastErr))
                                                {
                                                    // 【2026-11-15】收兵日志带时间戳与现场：
                                                    // "活跃=0 但换链耗时 70 秒"这类问题只有量化了
                                                    // 收兵→全员退出→换链各段耗时才能定位。
                                                    Log?.Invoke(string.Format(
                                                        "[诊断·收兵] 直链签名过期，全体收兵 t={0:mm\\:ss\\.fff} "
                                                        + "活跃={1} 挂片={2} 空闲={3}",
                                                        DateTime.Now.TimeOfDay,
                                                        Volatile.Read(ref activeConns),
                                                        Volatile.Read(ref claimedWorkers),
                                                        Volatile.Read(ref idleWorkers)));
                                                    try { watchdog.Cancel(); } catch { }
                                                }

                                                if (code == 429 || code == 503)
                                                    OnThrottled();   // 服务端明确限流：收窄并发闸门
                                                fatal = !IsTransientStatus(code);
                                                if (fatal) break;
                                                continue;
                                            }

                                            using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                            {
                                                // 每个分片独立开一个文件流。
                                                //
                                                // 曾经为了"省掉反复 open/close"改成 worker 级复用，
                                                // 但那是过度优化：现代 Windows 上一次 open/close 只有微秒级，
                                                // 768 片总计不过几毫秒，几乎白省；代价却是
                                                // ① 缓冲里的数据不随关闭自动落盘，断点续传可能记了账但盘上还是空洞
                                                // ② 512 个流句柄长期占用
                                                // 所以改回每片独立流：Dispose 时自动 flush，简单且正确。
                                                FileStream wfs;
                                                if (mergeMode)
                                                {
                                                    // 独立分片：写到自己的分片文件，从当前已写长度续写。
                                                    // 注意 reqStart 是"在整个文件里的偏移"，
                                                    // 而分片文件里只需从尾部追加 —— 两者语义不同，别混。
                                                    // 同上：Asynchronous 让写盘不占线程（overlapped IO）
                                                    wfs = new FileStream(PartPath(partsDir, idx), FileMode.OpenOrCreate,
                                                              FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                                              FileOptions.SequentialScan | FileOptions.Asynchronous);
                                                    wfs.Seek(0, SeekOrigin.End);
                                                }
                                                else
                                                {
                                                    // FileOptions.Asynchronous：**必须加**。
                                                    // 不加的话，.NET Framework 的 FileStream.WriteAsync
                                                    // 会退化成"在线程池上同步写" —— 每个 worker 写盘时
                                                    // 真的占住一个线程池线程，512 并发就要 512 个线程，
                                                    // 于是 NetworkConfig 里不得不 SetMinThreads(512)，
                                                    // 上下文切换 + GC 暂停被放大 → CPU 飙高。
                                                    // 加了之后走 overlapped IO，写盘不再占线程。
                                                    wfs = new FileStream(dest, FileMode.Open, FileAccess.Write,
                                                              FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                                              FileOptions.RandomAccess | FileOptions.Asynchronous);
                                                    wfs.Seek(reqStart, SeekOrigin.Begin);
                                                }

                                                using (wfs)
                                                {
                                                    try
                                                    {
                                                        // 【2026-11-02 新增】下载中途的"主动让片"。
                                                        //
                                                        // 【解决什么】上面那套动态窃取/尾部收缩只在
                                                        // **领片那一瞬间**生效。一旦某条连接拿到一个
                                                        // 10MB 的大片开始读，中途再也不会切 —— 于是
                                                        // 当别的连接都下完了、只剩这一条在磨时，总速度
                                                        // 就崩到几 B/s，用户看到「1/11 连接」。
                                                        // 实测：UC 的 10.71MB 文件收尾时 7 B/s。
                                                        //
                                                        // 【做法】每读若干块检查一次活跃连接数；
                                                        // 若明显低于 workerCount，且本片还剩足够多，
                                                        // 就把**尚未下载的后半段**切出来放回队列，
                                                        // 让空转的 worker 来领。
                                                        // 只改 part.E（收缩自己的右边界），
                                                        // 不动任何已写字节 → 断点续传元数据仍然兼容。
                                                        long nextYieldCheck = written + YieldCheckBytes;
                                                        // 【2026-11-09 修】让片检查改成**按时间**触发。
                                                        // 原来按字节（每 512KB）→ 8 B/s 时要 17 小时才检查一次，
                                                        // 收尾慢速期永远不触发，方向完全反了。
                                                        long nextYieldMs = NowMs() + YieldCheckMs;
                                                        // 【2026-11-09】让片判据诊断的限频戳
                                                        long diagYieldMs = 0;
                                                        while (true)
                                                        {
                                                            cancelToken.ThrowIfCancellationRequested();
                                                            if (pause != null)
                                                                await pause.WaitIfPausedAsync(cancelToken).ConfigureAwait(false);

                                                            // ---- 中途让片检查（按时间）----
                                                            long nowMs = NowMs();
                                                            if (nowMs >= nextYieldMs)
                                                            {
                                                                nextYieldMs = nowMs + YieldCheckMs;

                                                                // 【2026-11-09 诊断】让片为什么没生效？
                                                                // 用户日志显示「活跃=3/36、剩3片各186KB、一条[让片]都没有」，
                                                                // 说明这里 either 没进判断、either 进了但提前 return。
                                                                // 把四个门槛的实际取值打出来，一眼就能看出卡在哪一条。
                                                                // ⚠️ 只在"确实该切"或"差一点该切"时打，避免刷屏。
                                                                if (diagYieldMs == 0 || nowMs - diagYieldMs >= 5000)
                                                                {
                                                                    long remHere0 = (part.E - part.S + 1) - Volatile.Read(ref part.W);
                                                                    int actNow0 = Volatile.Read(ref activeConns);
                                                                    // 只有"活跃偏低 + 剩余量接近门槛"才值得记录，
                                                                    // 否则 29 个 worker 每 5 秒各打一行，日志会被冲垮。
                                                                    bool worthLog = actNow0 * 4 < workerCount * 3
                                                                        && remHere0 >= YieldMinRemainBytes / 2
                                                                        && queue.Count == 0;
                                                                    if (worthLog)
                                                                    {
                                                                        diagYieldMs = nowMs;
                                                                        Log?.Invoke(string.Format(
                                                                            "[诊断·让片判据] 片{0} 活跃={1}/{2} 本片剩={3} 队列={4} "
                                                                            + "| 需: 活跃<{5} 剩>={6} → {7}",
                                                                            idx, actNow0, workerCount, Fmt(remHere0),
                                                                            queue.Count, (workerCount * 3 / 4),
                                                                            Fmt(YieldMinRemainBytes),
                                                                            remHere0 >= YieldMinRemainBytes ? "应切" : "剩太少不切"));
                                                                    }
                                                                }

                                                                // 【2026-11-09 修】让片现在会**掐断自己**并返回 true。
                                                                // 这时必须放弃本片、回领片循环 —— 不能继续把整片下完，
                                                                // 否则切出去的区间会被下两遍（done 虚高、超总大小）。
                                                                // yieldedSelf 让 catch 分支知道"别再把本片塞回队列"。
                                                                yieldedSelf = TryYieldTailOfPart(plan, part, idx, queue, splitLock,
                                                                        Volatile.Read(ref activeConns), workerCount,
                                                                        new[] { partCapacity }, pcts);
                                                                if (yieldedSelf)
                                                                {
                                                                    // 本片剩余部分已交给队列，自己回去领新活。
                                                                    // 走到 catch(OperationCanceledException) 里按"被抢占"处理：
                                                                    // 不计失败、不退避。
                                                                    //
                                                                    // 若本片被收缩成"一个字节都不剩"（W 已等于新长度），
                                                                    // 补一次完成标记 —— 合并线程要等它才敢删分片文件。
                                                                    if (mergeMode && Volatile.Read(ref part.W) >= (part.E - part.S + 1))
                                                                        Volatile.Write(ref partDone[idx], 1);
                                                                    throw new OperationCanceledException(partToken);
                                                                }
                                                            }

                                                            // 【2026-11-09 诊断】卡在读上的连接是"尾部掉速"最可疑的成因：
                                                            // net48 下内容流 ReadAsync **不响应取消令牌**（代码里早有注释），
                                                            // 若 CDN 掐着连接不发数据，worker 会一直阻塞在这里，
                                                            // 抢占的 cts.Cancel() 也掐不断，只能等 TCP 超时（可达数分钟）。
                                                            // 这行日志能直接回答："到底卡了多久、还是根本没数据"。
                                                            long readStartedMs = NowMs();

                                            // 🚨🚨【2026-11-10 修·真正的根因】给**每一次 Read 单独计时**。
                                            //
                                            // 【用户实测】进度才 76.5%（远没到收尾）就整片停死：
                                            //   19:55:00 剩14片 63.7KB/s 活跃=5/22
                                            //   19:55:22 剩14片   0 B/s  活跃=5/22   ← 完全不动
                                            //   片6[0 B/127.1KB worker#4]          ← 领了片一字节没收到
                                            // 且全程**没有一条 [互助]** —— 因为 worker 全卡在这次
                                            // ReadAsync 里，压根回不到"领片循环"，互助没机会触发。
                                            //
                                            // 【为什么 HttpClient.Timeout 不够】它是**整个请求的总时长**，
                                            // 且设成了 300 秒。CDN 把连接挂住时，这 300 秒内
                                            // 这条 ReadAsync 就是不返回 —— 期间该 worker 完全失能。
                                            //
                                            // 【Gopeed 怎么做的】它不在 client 上设总超时，而是把响应体
                                            // 包一层 TimeoutReader（internal/protocol/http/timeout_reader.go），
                                            // **每次 Read 独立计时 15 秒**，超时就放弃这一路重连：
                                            //     ctx, cancel := context.WithTimeout(..., tr.timeout)
                                            //     select { case <-done: ...; case <-ctx.Done(): return 0, ctx.Err() }
                                            //
                                            // 【C# 的等效做法】net48 的 Content 流读取**不响应 CancellationToken**
                                            // （本文件多处注释记着这个事实），所以不能用 ioTok 打断它；
                                            // 必须用 Task.WhenAny 做"看门狗竞速"：读任务 vs 超时任务，
                                            // 谁先完成用谁。超时就放弃本次读、抛异常走重试（下一次是全新连接）。
                                            var readTask = stream.ReadAsync(buf, 0, buf.Length, ioTok);
                                            var timeoutTask = Task.Delay(
                                                TimeSpan.FromSeconds(ReadTimeoutSec), cancelToken);
                                            var readWinner = await Task.WhenAny(readTask, timeoutTask).ConfigureAwait(false);
                                            if (readWinner != readTask)
                                            {
                                                // 读超时：这条连接被 CDN 挂住了。
                                                // ⚠️ 不能 await readTask（它会永远不完成），
                                                //    只挂一个观察者吞掉它的最终异常，避免 UnobservedTaskException。
                                                readTask.ContinueWith(t => { var _ = t.Exception; },
                                                    TaskContinuationOptions.OnlyOnFaulted);
                                                cancelToken.ThrowIfCancellationRequested();
                                                throw new IOException(string.Format(
                                                    "读取超时（{0}s 无数据，疑似 CDN 挂起连接）", ReadTimeoutSec));
                                            }
                                            int n = readTask.Result;
                                            if (n <= 0)
                                                break;

                                            // 【2026-11-09 诊断】这一次读花了多久？>8 秒说明连接被 CDN 掐住了。
                                            // 只在异常慢的时候打，正常读取一行都不输出。
                                            long readCostMs = NowMs() - readStartedMs;
                                            if (readCostMs >= 8000)
                                            {
                                                Log?.Invoke(string.Format(
                                                    "[诊断·慢读] 片{0} 一次 ReadAsync 花了 {1}s 才返回 {2} 字节"
                                                    + "（进度 {3}/{4}）。net48 的流读取不响应取消令牌，"
                                                    + "抢占掐不断这种阻塞。",
                                                    idx, readCostMs / 1000.0, n,
                                                    Fmt(part.W), Fmt(part.E - part.S + 1)));
                                            }

                                            // ==================== 慢连接重连（2026-11-10 晚）====================
                                            //
                                            // 【它解决什么】CDN 对个别连接的限速很刁钻：每次都卡在超时**之前**
                                            // 给一点数据（实测 12.8s 回 4KB、18.9s 回 4KB ≈ 216~319 B/s），
                                            // 于是 20 秒看门狗永远抓不到，连接就那么一直"慢而不死"地磨。
                                            // 用户实测日志：35 条这种连接叠起来，总速度只有几 KB/s，
                                            // 收尾阶段甚至出现「活跃=0/33、速度=0 B/s」。
                                            //
                                            // 【为什么不能只靠让片】让片是把活交给**别的连接**，
                                            // 但如果所有连接都被限速（同一批 CDN 节点），转手也没用。
                                            // 真正的解法是**换一条新连接**——新连接会拿到不同的节点。
                                            //
                                            // 【判据】连续 SlowReadStrikes 次读都慢于 SlowReadBytesPerSec
                                            // → 这条连接判定为"坏"，抛异常走重试路径（下次是全新连接）。
                                            //
                                            // ============ 【2026-11-15 二次修正·用户实测报错】============
                                            // 用户截图：「失败: IOException: 连接持续过慢（3 次慢读，
                                            // 最后一次 7344 B/s），主动重连换节点」progress 72.7%。
                                            // 7344 B/s = 7.2KB/s —— **这根本不是慢连接**，却被判死。
                                            //
                                            // 【根因：用单次 ReadAsync 的耗时当速率】上次把门槛提到 12KB/s
                                            // 后更暴露了这个问题：一次 read 只返回 4096 字节是**正常现象**
                                            //（TCP 分段、64KB 缓冲区尚未填满），拿 n*1000/readCostMs
                                            // 算出来的是"这一次 read 的瞬时值"，不是连接的真实吞吐。
                                            //
                                            // 【改法·对齐 Gopeed 的 tailSample 思路】用**本次 attempt 的
                                            // 累计窗口**算平均速率：attempt 已跑够 SlowReadWindowMs，
                                            // 且「累计字节 / 累计耗时」仍低于门槛，才算这条连接真的慢。
                                            // 这样 7KB/s 的连接不会被误杀（它累计下来就是 7KB/s > 2KB/s）。
                                            // 门槛同时降回 2KB/s（12KB/s 是 YunX 的"抢占"门槛，
                                            // 用于决定"要不要把活分给别人"，不是"要不要掐断连接"——
                                            // 掐断要付 TLS 握手成本，判据必须严得多）。
                                            long remainHere = Math.Max(0, (part.E - part.S + 1) - written);
                                            if (readCostMs >= 500 && n > 0
                                                && slowReconnects < SlowReconnectMaxPerPart
                                                && remainHere >= SlowReconnectMinRemainBytes)
                                            {
                                                // 累计窗口速率：本次 attempt 从开始到现在
                                                long attemptElapsedMs = NowMs() - attemptStartMs;
                                                long attemptBytes = written - attemptStartWritten;
                                                if (attemptElapsedMs >= SlowReadWindowMs && attemptBytes > 0)
                                                {
                                                    long avgBps = attemptBytes * 1000L / Math.Max(1, attemptElapsedMs);
                                                    if (avgBps < SlowReadBytesPerSec)
                                                    {
                                                        slowReadStrikes++;
                                                        if (slowReadStrikes >= SlowReadStrikes)
                                                        {
                                                            slowReconnects++;
                                                            // 【2026-12-14 日志精简】首条重连打详细信息，
                                                            // 之后每 10 条打一条汇总，避免 N 片×3 次刷屏。
                                                            int rcCount = Interlocked.Increment(ref _slowReconnectLogCount);
                                                            if (rcCount == 1)
                                                            {
                                                                Log?.Invoke(string.Format(
                                                                    "[慢连接重连] 片{0} 连接平均速率仅 {1} B/s"
                                                                    + "（{2} 秒内 {3}，已连续 {4} 次采样偏低）"
                                                                    + " → 掐断重连换节点（第 {5}/{6} 次）。"
                                                                    + "后续同类日志将每 10 次汇总一条。",
                                                                    idx, avgBps, attemptElapsedMs / 1000,
                                                                    Fmt(attemptBytes), slowReadStrikes,
                                                                    slowReconnects, SlowReconnectMaxPerPart));
                                                            }
                                                            else if (rcCount % 10 == 0)
                                                            {
                                                                Log?.Invoke(string.Format(
                                                                    "[慢连接重连·汇总] 累计已掐断 {0} 次（最近：片{1} {2} B/s，第 {3}/{4} 次）。",
                                                                    rcCount, idx, avgBps,
                                                                    slowReconnects, SlowReconnectMaxPerPart));
                                                            }
                                                            // 抛 IOException 而非 OperationCanceledException：
                                                            // 前者会走"失败重试"路径（重试 = 新建连接 = 换节点），
                                                            // 后者会被上层当成"被抢占"处理、原样退回队列，
                                                            // 那样就变成"同一条烂连接反复领同一片"的死循环。
                                                            // ⚠️ 已写入的字节都在 part.W 里，重连后从这里续传，不丢数据。
                                                            throw new IOException(string.Format(
                                                                "连接平均速率过低（{0} B/s），主动重连换节点", avgBps));
                                                        }
                                                    }
                                                    else
                                                    {
                                                        // 恢复正常 → 把连续计数清零，避免"间隔性慢"被累积成故障
                                                        slowReadStrikes = 0;
                                                    }
                                                }
                                            }
                                            else if (slowReconnects >= SlowReconnectMaxPerPart
                                                     && slowReadStrikes >= SlowReadStrikes)
                                            {
                                                // ============ 【2026-12-10 修·UC 大文件尾部断崖】============
                                                // 用户实测：UC 340.76MB 下到 90.3%（剩 40MB）时 30/256 连接、13 B/s，
                                                // 掐断 3 次后旧逻辑"认了这条慢连接继续读"—— 13 B/s 磨 40MB 要 35 天，
                                                // 最终被停滞看门狗中止；而用户手动重试（换链换节点）立刻回到 1.56MB/s。
                                                // 对照 gopeed：readTimeout 15s + 64 次重试、从 Begin+Downloaded 续传；
                                                // GeZi 慢读重试限 3 次，故大剩余量的慢片不该认输，
                                                // 应置位 _forceLinkRefresh 让外层主循环换链换节点。
                                                //
                                                // 判据：本片剩余 >8MB，或 >剩余总量的一半。
                                                //   · 满足 → 置 _forceLinkRefresh + 掐 watchdog 让全体 worker 收兵
                                                //     （与签名过期同款收兵机制），外层据此换链、从断点续传；
                                                //   · 不满足（快下完的小片）→ 保留原"接受慢连接"行为，不搅黄正常收尾。
                                                // ⚠️ 已写字节全在 part.W 里，换链续传从 Begin+Downloaded 开始，一字节不丢。
                                                long globalRemain = Volatile.Read(ref remainBytesNow);
                                                long avgBpsHere = (written - attemptStartWritten) * 1000L
                                                    / Math.Max(1, NowMs() - attemptStartMs);
                                                bool bigRemain = remainHere > 8L * 1024 * 1024
                                                    || (globalRemain > 0 && remainHere * 2 > globalRemain);
                                                if (bigRemain)
                                                {
                                                    _forceLinkRefresh = true;
                                                    try { watchdog.Cancel(); } catch { }
                                                    Log?.Invoke(string.Format(
                                                        "[诊断·慢读] 片{0} 已掐断重连 {1} 次仍慢（{2} B/s），"
                                                        + "且本片剩 {3}（剩余量很大）→ 不再认输，请求换链换节点后从断点续传。",
                                                        idx, slowReconnects, avgBpsHere, Fmt(remainHere)));
                                                    throw new IOException(string.Format(
                                                        "连接持续过慢（{0} B/s）且本片剩 {1}，主动收兵换链换节点",
                                                        avgBpsHere, Fmt(remainHere)));
                                                }
                                                // 小剩余量：认了这条慢路，把计数清掉继续读。
                                                slowReadStrikes = 0;
                                                bool logAccepted;
                                                lock (_slowAcceptedLoggedParts)
                                                    logAccepted = _slowAcceptedLoggedParts.Add(idx);
                                                if (logAccepted)
                                                    Log?.Invoke(string.Format(
                                                        "[诊断·慢读] 片{0} 已掐断重连 {1} 次仍慢，接受当前连接继续读"
                                                        + "（本片剩 {2}，慢也比反复重连强）。同一片后续不再重复提示。",
                                                        idx, slowReconnects, Fmt(remainHere)));
                                            }

                                            // 🚨🚨【2026-11-09 修·数据正确性】按**实时**右边界截断。
                                            //
                                            // 【用户实测】新任务下到 100% 时显示
                                            // 「31.34 MB / 29.49 MB」—— 已下载**超过**文件总大小，
                                            // 而且最后速度归 0 卡死。
                                            //
                                            // 【根因】这是 2026-11-02 加"中途让片"时引入的：
                                            //   ① 领片时 `segSize = part.E - part.S + 1` 算一次，之后冻结；
                                            //   ② HTTP 请求的 Range 在**发请求那一刻**用当时的 part.E；
                                            //   ③ 让片（TryYieldTailOfPart）会**中途把 part.E 改小**；
                                            //   ④ 但已发出的响应不会被回撤 —— 服务端仍按旧 Range
                                            //      把数据一路送到底；
                                            //   ⑤ 这里的写入循环**原来完全不看 part.E**，
                                            //      收到多少就写多少、`done` 加多少。
                                            // 结果：被让出去的那段数据在**自己**这里也写了一遍，
                                            // done 因此虚高（31.34 > 29.49），而新片还会再下一遍同样的区间。
                                            //
                                            // 对比 YunX：它的 ElasticAllocator.take() 一次性给出
                                            // `LongRange`，worker 拿到后**边界永不改变**，
                                            // 所以根本没这个窗口期。GeZi 的让片是"事后收缩"，
                                            // 必须自己补上这个不变量。
                                            //
                                            // 【修法】每读一块都重新读 part.E，只接受**还属于本片**的字节；
                                            // 超出的部分直接丢弃（最多浪费当前请求的尾巴，可接受）。
                                            long liveEnd = part.E;                    // 实时右边界（让片可能刚改小）
                                            long allowedSize = liveEnd - part.S + 1;
                                            if (allowedSize < 0) allowedSize = 0;
                                            long remainAllowed = allowedSize - written;
                                            if (remainAllowed <= 0)
                                                break;                                // 已经没有属于本片的空间
                                            if (n > remainAllowed)
                                                n = (int)remainAllowed;               // 截断超出部分

                                            // 【2026-10-20 移植】暂停必须在**写盘前**再查一次：
                                            // net48 下内容流读取**不响应取消令牌**（实测确认，见原仓库同处注释），
                                            // 暂停那一刻在途的读会带着数据正常返回 —— 若这里不拦，就照样写盘、
                                            // done 照样涨，用户看到的就是「点了暂停、进度条还在涨、慢慢才停」。
                                            // 已读到的数据留在 buf 里，恢复后原样写入：不丢、不重复。
                                            if (pause != null)
                                                await pause.WaitIfPausedAsync(cancelToken).ConfigureAwait(false);
                                            await wfs.WriteAsync(buf, 0, n, partToken).ConfigureAwait(false);
                                                            written += n;
                                                            part.W = written;
                                                            Interlocked.Add(ref done, n);
                                                            // 【2026-11-10】记下"这一片刚有新字节落盘"，
                                                            // 供 TryHelpOtherPart 判断是否已卡住。
                                                            try { Volatile.Write(ref partLastWriteMs[idx], NowMs()); } catch { }
                                                        }
                                                    }
                                                    finally
                                                    {
                                                        // 【2026-11-15】Decrement 已移到 attempt 级 finally
                                                        //（与"发请求前"的 Increment 配对），这里不再处理。
                                                    }
                                                }

                                                // 🚨【2026-11-09 修】判定"本片是否下完"必须用**实时**边界，
                                                //   不能用领片时冻结的 segSize —— 让片会中途把 part.E 改小，
                                                //   用旧 segSize 判断会把"已被收缩的片"误判成不完整，
                                                //   于是一遍遍重试（这也是"最后 0 B/s 卡死"的成因之一）。
                                                long finalSize = part.E - part.S + 1;
                                                if (written < finalSize)
                                                {
                                                    // 连接被中途掐断：已写入的部分保留（part.W 已更新），
                                                    // 下一轮重试会从断点继续，不会重复下载。
                                                    lastErr = "分片不完整 " + written + "/" + finalSize;
                                                    continue;
                                                }
                                            }

                                            // ==================== 【2026-11-17 新增·防线一】====================
                                            // 分片写满、流已关闭，但**还没通知合并线程**——这是唯一能
                                            // "在坏数据进入目标文件之前拦下它"的时机。
                                            // 可疑判据：最长连续零段 ≥1MB，或零占比 ≥95% 且片 ≥4MB。
                                            // 判为可疑后**重下对比**裁决（两次一致 = 源数据本来如此 → 放行）。
                                            if (mergeMode && IntegrityChecker.Level != IntegrityChecker.VerifyLevel.Off)
                                            {
                                                try
                                                {
                                                    string partFile = PartPath(partsDir, idx);
                                                    long expectBytes = part.E - part.S + 1;
                                                    IntegrityChecker.ZeroScan scan;
                                                    if (IntegrityChecker.IsPartSuspicious(partFile, expectBytes, out scan))
                                                    {
                                                        int extra = ++extraDl[idx];
                                                        if (extra <= IntegrityChecker.ReDownloadMaxPerPart)
                                                        {
                                                            Log?.Invoke(string.Format(
                                                                "[完整性] 分片 {0} 可疑（最长零段 {1}，零占比 {2:P1}），"
                                                                + "自动重下对比（第 {3}/{4} 次）。",
                                                                idx, IntegrityChecker.FmtBytes(scan.MaxZeroRun),
                                                                scan.ZeroRatio, extra,
                                                                IntegrityChecker.ReDownloadMaxPerPart));

                                                            bool replaced = await ReDownloadPartForCompareAsync(
                                                                linkBox.Url, h, part, partsDir, idx, partToken)
                                                                .ConfigureAwait(false);

                                                            // 对本片所在文件重扫，看换完之后是否还有零段
                                                            IntegrityChecker.ZeroScan scan2;
                                                            IntegrityChecker.IsPartSuspicious(partFile, expectBytes, out scan2);
                                                            if (!scan2.Suspicious)
                                                            {
                                                                Log?.Invoke("[完整性] 分片校验通过（"
                                                                    + (replaced ? "已替换为正确内容" : "重下内容一致，源数据本身如此")
                                                                    + "），继续。");
                                                            }
                                                            else if (!replaced)
                                                            {
                                                                // 重下两次内容完全一致且仍含零段 → 源文件本来如此。
                                                                Log?.Invoke(string.Format(
                                                                    "[完整性] 分片 {0} 重下 {1} 次内容一致且仍含大零段 "
                                                                    + "→ 判定为源数据本身如此，放行。", idx, extra));
                                                            }
                                                        }
                                                        else
                                                        {
                                                            // 重试耗尽：不再无限重下（与 MaxSegmentRetries 同义）。
                                                            Log?.Invoke(string.Format(
                                                                "[完整性] 分片 {0} 内容校验反复未通过"
                                                                + "（最长零段 {1}），已重下 {2} 次。保留分片与进度，"
                                                                + "可稍后重试；若始终复现建议更换下载源。",
                                                                idx, IntegrityChecker.FmtBytes(scan.MaxZeroRun), extra));
                                                            AddError(string.Format(
                                                                "分片 {0} 内容校验反复未通过（最长零段 {1}）",
                                                                idx, IntegrityChecker.FmtBytes(scan.MaxZeroRun)));
                                                        }
                                                    }
                                                }
                                                catch (OperationCanceledException)
                                                {
                                                    throw;
                                                }
                                                catch (Exception ex)
                                                {
                                                    // 校验器自身出错绝不阻断下载
                                                    Log?.Invoke("[完整性] 分片校验出错（已跳过）: " + ex.Message);
                                                }
                                            }
                                            // ==================== 防线一结束 ====================

                                            // 本分片完整落盘、且文件流已关闭 → 通知合并线程可以取走了。
                                            // 必须在 using 之外置位：提前置位会让合并线程
                                            // 在文件还没 flush/关闭时就去读，拿到残缺数据。
                                            if (mergeMode)
                                                Volatile.Write(ref partDone[idx], 1);

                                            lastErr = null;
                                            break;   // 本分片完成
                                        }
                                    }
                                    // 【2026-10-13 新增】暂停掐断在途读 —— 必须排在"抢占"那个 catch 之前：
                                    // 抢占用的是 partToken，这里只可能是 ioCts 里的「暂停令牌」触发的。
                                    catch (OperationCanceledException)
                                        when (pause != null && pause.IsPaused && !cancelToken.IsCancellationRequested)
                                    {
                                        // 不是错误、不算失败重试、不清进度：
                                        // 置 -1 让下一次循环从 attempt=0 重新开始 —— 既不消耗重试预算，
                                        // 也不会把之前累积的退避延迟（500ms × 2^n）带到恢复后的第一请求上。
                                        lastErr = null;
                                        attempt = -1;
                                        continue;
                                    }
                                    // 【关键】先判抢占，再判真取消。
                                    // 抢占用的是 partToken（片级），全局 cancelToken 并未取消；
                                    // 若顺序颠倒或只用一个 catch，抢占就会被误当成用户取消 ——
                                    // 那会把整个任务的进度清掉（ClearPartial），是灾难性的。
                                    //
                                    // 抢占的处理照云析：已写字节全部保留在 part.W，
                                    // 分片重新入队，**不计失败、不退避**，下一轮从断点续。
                                    catch (OperationCanceledException)
                                        when (partToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
                                    {
                                        // 回普通队列前释放认领，下一轮才能重新领到这一片
                                        Interlocked.Exchange(ref claimed[idx], 0);
                                        // 【2026-11-09 修】让片已经把这个片的剩余部分切出去、
                                        // 并把本片收缩成"已下完"。此时**不能**再把它塞回队列 ——
                                        // 否则 worker 领到后要走一遍无用判断，更糟的是若边界处理
                                        // 有偏差就会和新片区间重叠、重复下载（done 虚高）。
                                        // 让片场景由 TryYieldTailOfPart 自己负责标记完成。
                                        if (!yieldedSelf)
                                            queue.Enqueue(idx);
                                        Interlocked.Increment(ref preemptedCount);
                                        // ⚠️ 【2026-10-04 修】必须把 lastErr 清掉再跳出。
                                        // 这片被抢占后会**重新入队、由别的 worker 接着下**，
                                        // 根本不是"这片失败"。但 lastErr 是**整片循环共享**的局部变量：
                                        // 若前面某次尝试刚记过一次网络错误、紧接着这次被抢占，
                                        // 循环外那句 `if (lastErr != null) AddError(...); return;`
                                        // 就会把**已经过期的错误**记成终态 → 整个任务被判失败
                                        // （实测：用户那个 987MB 的 mp4 数据其实全下全了，
                                        //  一个空洞都没有，却因为这种残留错误报"下载失败"）。
                                        lastErr = null;
                                        break;   // 跳出 attempt 循环，回去领下一片
                                    }
                                    catch (OperationCanceledException oce)
                                    {
                                        // 🚨【2026-11-09 新增·必须】HttpClient.Timeout 到点会抛
                                        // TaskCanceledException（继承自 OperationCanceledException），
                                        // 而下面的 catch-all 会把它当成「用户取消」→ **整个任务被判失败**。
                                        // 但它其实只是"这一片被 CDN 挂太久"，应当按普通网络错误重试。
                                        //
                                        // 判据：partToken 没被取消 && 外部 cancelToken 也没取消
                                        //       → 既不是抢占也不是用户取消 → 那就是超时。
                                        if (!partToken.IsCancellationRequested && !cancelToken.IsCancellationRequested)
                                        {
                                            lastErr = "请求超时（" + DownloadRequestTimeoutSec + "s 未完成，疑似 CDN 挂起连接）";
                                            continue;   // 走重试（下一次会是全新连接）
                                        }

                                        Interlocked.Exchange(ref cancelled, 1);
                                        AddError("已取消");
                                        // 同前：仅外部令牌取消才算用户取消
                                        if (cancel.IsCancellationRequested)
                                            Interlocked.Exchange(ref userCancelled, 1);
                                        return;
                                    }
                                    catch (Exception ex)
                                    {
                                        lastErr = ex.GetType().Name + ": " + ex.Message;
                                    }
                                    finally
                                    {
                                        // 【2026-11-15】与 attempt 开头"发请求前"的 Increment 配对：
                                        // 一次 attempt（建连 + 读响应体）整体算作"这条连接在工作"。
                                        Interlocked.Decrement(ref activeConns);
                                        if (ioCts != null)
                                        {
                                            try { ioCts.Dispose(); } catch { }
                                        }
                                    }
                                }

                                if (lastErr != null)
                                {
                                    // 【2026-11-15 关键修复·回归】这里原来调 AddError(lastErr) ——
                                    // **整个任务会被判失败**，用户截图就是这样：
                                    //   「失败: IOException: 连接持续过慢（3 次慢读，最后一次 7344 B/s）…」
                                    //   进度 830.28MB / 1.11GB（72.7%），实际数据好端端在盘上。
                                    // AddError 的语义是"任务级致命错误"，而这里只是**单片**重试耗尽 ——
                                    // 片放弃了就去下别的片，剩下的收尾再统一处置（见下方 abandoned 分支）。
                                    // 现在只记日志，不进 errors。
                                    abandonedParts.TryAdd(idx, 0);
                                    Interlocked.Exchange(ref claimed[idx], 0);
                                    Log?.Invoke(string.Format(
                                        "[诊断·放弃] 片{0} 重试耗尽（{1}），标记放弃；worker 继续领其他片（并发不塌）",
                                        idx, Trim(lastErr, 120)));
                                    continue;
                                }
                            }
                            finally
                            {
                                // 本片结束（无论完成/失败/被抢占），都要把采样状态清掉，
                                // 否则看门狗会拿一个已失效的 worker 编号去判定。
                                Volatile.Write(ref wCts[workerNo], null);
                                Volatile.Write(ref wCurPart[workerNo], -1);
                                if (pcts != null)
                                {
                                    try { pcts.Dispose(); } catch { }
                                }
                                // 软并发闸门的"在飞"计数必须在这里减 ——
                                // 上面有 continue（分片已完整时），只有 finally 能保证一定执行。
                                Interlocked.Decrement(ref activeWorkers);
                                Interlocked.Decrement(ref claimedWorkers);   // 【2026-11-15 诊断】配对
                                if (gateTaken)
                                    gate.Release();
                            }
                        }
                    }, cancelToken);
                }

                try
                {
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
                finally
                {
                    // 【2026-10-25】先停掉"提前换链"的后台任务：
                    // 下载都结束了还去刷取链接口毫无意义，而且会占着并发额度。
                    try { prefetchStop.Cancel(); } catch { }
                    try { prefetchStop.Dispose(); } catch { }

                    // 【顺序很关键】先把"worker 已全部结束"告诉 reporter，
                    // 再排空合并线程 —— 这期间 reporter 仍在跑，UI 能看到「正在合并分片」。
                    //
                    // 原来这里是"先 stop.Cancel() 停掉 reporter，再 await mergeTask"，
                    // 于是整个收尾期（100GB 文件可能好几分钟）界面**完全冻结**在
                    // 「进度 100% + 速度 0 + 状态下载中」→ 用户判定为卡死（实测反馈）。
                    //
                    // ⚠️ 值取 `mergeMode` 而不是恒 `true`：共写模式没有合并阶段，
                    //    标志位若为 true，reporter 会在收尾那一瞬误报「正在合并分片」。
                    Volatile.Write(ref workersDoneBox[0], mergeMode);

                    // 合并线程收尾：先让它把"已经就绪"的分片排空，再退出。
                    // 直接取消而不排空，会留下一批已经下好、却白占空间的分片文件。
                    mergeStop.Cancel();
                    if (mergeTask != null)
                    {
                        try { await mergeTask.ConfigureAwait(false); } catch { }
                    }

                    // 合并排空完了，才停进度上报线程
                    stop.Cancel();
                    try { await reporter.ConfigureAwait(false); } catch { }

                    SavePlan(metaPath, plan);
                }

                if (cancelled != 0 || errors.Count > 0)
                {
                    if (cancelled != 0)
                    {
                        // 区分三种"中断"，处理方式完全不同：
                        // - 看门狗判定停滞（stalledFlag=1）：环境问题，不是用户意愿。
                        //   必须保留已下载部分和 .qmeta，让用户换低线程数后能续传。
                        // - 用户主动取消（userCancelled=1）：按预期清掉半成品，不留垃圾。
                        // - 其它（反压取消、range-not-supported 等）：环境/协议问题，
                        //   同样必须保留进度 —— 这部分以前会误删，属真实缺陷。
                        if (stalledFlag != 0)
                        {
                            // crawlFlag=1 与 stalledFlag=1 走同一条"保留断点、交给上层换链"
                            // 的路径，但对用户的说明必须区分：
                            //  · 停滞   = 一个字节都不动（45 秒）
                            //  · 慢速爬行 = 在动但极慢（20 秒 < 16KB/s）
                            // 混用措辞会让用户以为"又卡死了"，而实际是"太慢，被主动放弃换链"。
                            return (false, crawlFlag != 0
                                ? "收尾阶段速度过低已中止（已保留断点，换新直链后自动续传）"
                                : "网络停滞已中止（已保留断点，降低线程数后重试可续传）");
                        }
                        if (userCancelled == 0)
                        {
                            // 不是用户点的取消 → 保留断点，不能删。
                            // （range-not-supported 会走下面的分支单独处理，不到这里。）
                            //
                            // 【2026-10-06 加固】和下面 errors 分支一样，**报失败前先验一次数据**：
                            // 数据其实已经全下全了、却报"失败"，用户会以为文件坏了不敢用。
                            // （10-04 那次只补了 errors 分支，漏了 cancelled 这条。）
                            bool cancelledButComplete;
                            if (mergeMode)
                            {
                                // 独立分片模式：目标文件是按序追加的，长度到位 ⇒ 每片都已合并进去。
                                // 走到这里合并线程已经被排空（上面的 finally），所以这个判据有效。
                                long finalLen = -1;
                                try { finalLen = new FileInfo(dest).Length; } catch { }
                                cancelledButComplete = finalLen == total;
                            }
                            else
                            {
                                // 共写模式：文件一开始就 SetLength(total)，看长度没意义，看实际写入字节数。
                                cancelledButComplete = Interlocked.Read(ref done) >= total;
                            }
                            if (cancelledButComplete)
                            {
                                // 🚨【2026-12-13 修】绝不能只看长度就报成功：
                                // 用户实测「重试后显示成功」的 .exe 文件大小完全正确，
                                // 内容却是随机字节（头 AD-84-2A-57，不是 MZ），运行不了。
                                // 这里统一走收尾内容校验（防线四文件头 + 尾零 + zip CRC）。
                                var verdict = await VerifyCompleteAsync(dest, total, cancelToken).ConfigureAwait(false);
                                if (verdict != null && verdict.Ok)
                                {
                                    Log?.Invoke("注意: 下载中途被判中断，但数据已全部到位且内容校验通过（"
                                        + Fmt(total) + "），按成功处理。");
                                    return (true, "");
                                }
                                // 内容损坏：清掉半成品整文件重下（损坏片段留在盘上只会让
                                // 下一次续传继续把坏数据当有效数据合并）。
                                Log?.Invoke("[完整性] 中断后长度到位但内容校验失败，保留分片、轮换通道后修复: "
                                    + (verdict == null ? "(校验器不可用)" : verdict.UserMessage));
                                return await RedownloadWholeAsync(url, dest, total, headers, progress, cancel, pause).ConfigureAwait(false);
                            }
                            return (false, "下载中断（已保留断点与已下载部分，重试可续传）");
                        }
                        ClearPartial(dest);
                        return (false, "已取消");
                    }
                    // ==================== 【2026-11-15 新增·收尾诊断】====================
                    // 放弃过哪些片、总共多少字节没下、错误原文是什么 —— 这三条能直接
                    // 回答"为什么报失败/为什么进度卡在某处"。
                    if (abandonedParts.Count > 0)
                    {
                        long abandonedBytes = 0;
                        var idxList = new System.Text.StringBuilder();
                        foreach (var kv in abandonedParts)
                        {
                            try
                            {
                                var pp = plan.Parts[kv.Key];
                                abandonedBytes += pp.E - pp.S + 1 - pp.W;
                            }
                            catch { }
                            if (idxList.Length < 200)
                                idxList.Append(kv.Key).Append(' ');
                        }
                        Log?.Invoke(string.Format(
                            "[诊断·放弃汇总] 放弃 {0} 片 / 未下 {1}（总 {2}）| 片号: {3}",
                            abandonedParts.Count, Fmt(abandonedBytes), Fmt(total), idxList));
                    }
                    if (errors.Count > 0)
                    {
                        Log?.Invoke(string.Format(
                            "[诊断·错误汇总] 共 {0} 条，前 3 条: {1}",
                            errors.Count, string.Join(" | ", errors.Take(3))));
                    }

                    string msg = string.Join("; ", errors.Take(3));
                    if (msg.Contains("range-not-supported"))
                    {
                        ClearPartial(dest);
                        return await DownloadSingleAsync(url, dest, headers, total, progress, cancel, pause).ConfigureAwait(false);
                    }

                    // 【2026-10-04 用户反馈】「下载报失败，但文件其实是好的」——
                    // 用户那个 987.72MB 的 mp4：全盘扫描**一个空洞都没有**、分片目录已空
                    // （说明全部合并完成），可任务却被标成「失败」，于是用户以为文件坏了不敢用。
                    // 根因是"错误计数"被当成了终态判据：某个 worker 在传输中断（连接被服务端掐断）
                    // 后退避重试 4 次仍失败 → AddError → 而那片数据**后来由别的 worker
                    // 或者该片被重新入队后补齐了**，errors 里却已经留下记录。
                    //
                    // → 报失败之前先验一次**数据本身**：到位了就算成功。
                    //   完整性是硬道理，错误计数只是过程指标。
                    //   注意：走到这里说明 cancelled == 0（用户取消/停滞都在上面 return 了），
                    //   所以不存在"用户明确不要了却报成功"的问题。
                    bool dataComplete;
                    if (mergeMode)
                    {
                        // 独立分片模式：目标文件是**按序追加**出来的（不预分配），
                        // 长度到位 ⇒ 每一片都已经合并进去了。
                        long finalLen = -1;
                        try { finalLen = new FileInfo(dest).Length; } catch { }
                        dataComplete = finalLen == total;
                    }
                    else
                    {
                        // 共写模式：文件一开始就 SetLength(total)，看长度没意义，
                        // 得看"真正写进去的字节数"是不是已经等于总大小。
                        dataComplete = Interlocked.Read(ref done) >= total;
                    }

                    if (!dataComplete)
                        return (false, msg);

                    // 🚨【2026-12-13 修】同上面的 cancelled 分支：长度到位 != 内容正确。
                    // 传输错误中断后如果内容是坏的，绝不能"按成功处理"。
                    var afterError = await VerifyCompleteAsync(dest, total, cancelToken).ConfigureAwait(false);
                    if (afterError != null && !afterError.Ok)
                    {
                        Log?.Invoke("[完整性] 传输错误后长度到位但内容校验失败，保留分片、轮换通道后修复: " + afterError.UserMessage);
                        return await RedownloadWholeAsync(url, dest, total, headers, progress, cancel, pause).ConfigureAwait(false);
                    }
                    Log?.Invoke("注意: 下载期间出现过传输错误（" + msg
                        + "），但数据已全部到位且内容校验通过（" + Fmt(total) + "），按成功处理。");
                }

                // ---- 收尾校验 ----
                // merge 模式必须确认目标文件真的长到了 total。
                // 差一个字节都不能算成功 —— 否则用户会拿到一个损坏的文件，
                // 界面上却显示"已完成"，比直接报错更糟。
                if (mergeMode)
                {
                    long finalLen = -1;
                    try { finalLen = new FileInfo(dest).Length; } catch { }
                    if (finalLen != total)
                    {
                        // 【2026-12-14】三方对账：目标文件真实长度 / 合并线程已搬字节 /
                        // 分片账本 ΣW——区分「没合并完」（重跑合并排空）与「没下完」
                        // （校准账本 + 保分片续传）。绝不 ClearPartial、不删有效分片。
                        return await ReconcileAndResumeAsync(url, dest, total,
                            Interlocked.Read(ref mergedBox[0]), headers, progress,
                            metaPath, partsDir, cancel, pause).ConfigureAwait(false);
                    }
                }

                // ==================== 【2026-11-17 新增·防线二+三】====================
                // 长度校验只拦得住"缺字节"，拦不住"长度正确、内容是零"的静默损坏
                //（真实案例：217MB 文件尾部 17.9MB 全 0x00，大小与文件头全部正常，
                //  游戏一加载就崩）。这里在删 .qmeta 之前做内容校验：
                //   防线二：尾部零填充扫描（<0.5s，只读尾部 ≤64MB）
                //   防线三：zip 逐条目 CRC32（.zip 自动启用，零误报）
                // ⚠️ 走到这里分片已合并删光 —— 校验失败**不能**再写"可重试续传"。
                if (mergeMode && IntegrityChecker.Level != IntegrityChecker.VerifyLevel.Off)
                {
                    try
                    {
                        var verdict = await IntegrityChecker.VerifyFinalFileAsync(
                            dest, total, IntegrityChecker.Level, m => Log?.Invoke(m), cancelToken)
                            .ConfigureAwait(false);
                        if (!verdict.Ok)
                        {
                            // 落盘证据（零洞区间 / 坏条目清单），供用户反馈与定位
                            IntegrityChecker.WriteReport(dest, verdict);
                            // 🚨【2026-12-14 架构纠正】绝不删分片！用户明确要求失败任务要能
                            // "继续续传尾部，不然之前的都白下了，浪费流量"。
                            // 保留目标文件 + .qmeta + 分片目录，轮换一次通道后从断点补下。
                            Log?.Invoke("[完整性] 收尾校验失败，保留全部分片与进度，轮换通道后修复: " + verdict.UserMessage);
                            return await RedownloadWholeAsync(url, dest, total, headers, progress, cancel, pause).ConfigureAwait(false);
                        }
                        if (verdict.PassedAsSource)
                        {
                            Log?.Invoke("[完整性] 已放行：尾部零段属于源文件本身的内容（zip CRC 全通过）。");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 校验器自身故障绝不能反过来判下载失败 —— 只记日志放行。
                        Log?.Invoke("[完整性] 校验过程出错（已跳过，不影响下载结果）: " + ex.Message);
                    }
                }

                try { File.Delete(metaPath); } catch { }
                // 【2026-10-21】完工时也扫一遍 File.Replace 的残留（~RF*.TMP）。
                // 用户实测反馈：下载完成、任务页显示已完成，但下载目录里还躺着一个
                // "xxx.mkv.qmeta~RF8db9bdf.TMP"（0.15MB）。那正是 SavePlan 里
                // File.Replace 的中间态没被清掉留下的。这里在做完最后一次 .qmeta 删除后
                // 顺手清干净，保证"下载完成 = 目录里只剩成品文件"。
                CleanupReplaceLeftovers(metaPath);
                if (mergeMode)
                {
                    // 分片文件在每片合并后即已删除，这里兜底清掉目录本身
                    try
                    {
                        if (Directory.Exists(partsDir))
                            Directory.Delete(partsDir, true);
                    }
                    catch { }
                }
                // 指定了 partsRoot 时，hash 目录是我们建的，空了也一并收掉（避免堆积空壳）
                if (!string.IsNullOrEmpty(_partsRoot))
                {
                    try
                    {
                        string baseDir = Path.GetDirectoryName(partsDirBase);
                        if (!string.IsNullOrEmpty(baseDir) && Directory.Exists(baseDir)
                            && Directory.GetFileSystemEntries(baseDir).Length == 0)
                            Directory.Delete(baseDir, false);
                    }
                    catch { }
                }

                // ---- 本次任务的实测报告 ----
                // 光让用户调数字是没用的：他没依据知道自己网络环境的甜点区在哪。
                // 这里把本次实测到的关键指标摊出来，让"该调多少"变得有据可依。
                try
                {
                    double secs = (DateTime.UtcNow - t0).TotalSeconds;
                    double avgSpeed = secs > 0 ? total / secs : 0;
                    long segBytes = plan.Parts.Count > 0 ? plan.Parts[0].E - plan.Parts[0].S + 1 : 0;

                    Log?.Invoke(string.Format(
                        "本次实测: {0}，用时 {1:F1} 秒，平均 {2}/s；并发 {3} 路，分片 {4} 片（每片约 {5}）。",
                        Fmt(total), secs, Fmt((long)avgSpeed), workerCount, plan.Parts.Count, Fmt(segBytes)));

                    // 把"每条连接实际跑多快"算出来。这是判断瓶颈的关键：
                    // 若单连接速度正常而总速度低 → 并发没铺满；
                    // 若单连接就慢 → 是服务端限速，加并发也救不回来。
                    if (workerCount > 0)
                    {
                        double perConn = avgSpeed / workerCount;
                        Log?.Invoke(string.Format(
                            "分连接: 平均每条 {0}/s。若这个值明显偏低（如低于 200 KB/s），" +
                            "说明是夸克 CDN 在限单连接速度，此时加大并发收益有限；" +
                            "若它很健康而总速度不理想，才说明还有并发空间。",
                            Fmt((long)perConn)));
                    }

                    if (throttleHits > 0)
                    {
                        Log?.Invoke(string.Format(
                            "建议: 本次触发了 {0} 次服务端限流，并发被压到 {1} 路。" +
                            "说明 {2} 路超出了你当前网络/账号的承受范围，下次直接选更低的档位会更稳。",
                            throttleHits, Volatile.Read(ref concurrencyTarget), _threads));
                    }
                    else if (avgSpeed > 0)
                    {
                        // 单位换算成 Mbps，便于和宽带办的速度对比
                        double mbps = avgSpeed * 8 / 1000.0 / 1000.0;
                        Log?.Invoke(string.Format(
                            "建议: 本次未触发限流，平均约 {0:F0} Mbps。若这已接近你的宽带带宽，" +
                            "说明已跑满、无需再调高；若明显偏低且是外网盘，可尝试再升一档。", mbps));
                    }

                    if (mergeMode)
                    {
                        Log?.Invoke(string.Format(
                            "边合并完成: 目标文件已按序拼装完毕（{0}），分片目录已清理，全程峰值占用约 1×。",
                            Fmt(total)));
                    }
                }
                catch { }

                Report(progress, total, total, 0);
                return (true, "");
            }   // end: using(linked)
        }

        private static bool PartsEqual(List<PartPlan> a, List<(long Start, long End)> b)
        {
            if (a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].S != b[i].Start || a[i].E != b[i].End)
                    return false;
            }
            return true;
        }

        private static void Report(IProgress<DownloadProgress> progress, long done, long? total, double speed,
            string phase = null)
        {
            if (progress == null)
                return;

            // 🚨【2026-11-10 修】`done` 永远不能超过 `total`。
            //
            // 【用户实测】任务页出现「5.76 MB / 4.76 MB」「6.71 MB / 5.68 MB」——
            // 已下载**超过**文件总大小。这种数字一出现，进度条就会算出 >100%，
            // 用户第一反应是"文件坏了/程序出错了"。
            //
            // 【为什么 done 会超】done 有两个累加来源，它们的口径可能不一致：
            //   ① 初始化时 `done += p.W`（读 .qmeta 里每片已写字节）；
            //   ② 下载时 `Interlocked.Add(ref done, n)`。
            // 而续传对账/让片/互助都会**直接改 plan.Parts[i].W**（收缩边界、
            // 校正磁盘长度），这些改动**不会回头修正 done** —— 于是 done 里
            // 残留了"已经被修正掉"的字节，越积越多。
            //
            // 【这里只做显示层钳制】真正让 done 与 W 对齐的修法要动累加逻辑，
            // 风险更大（涉及续传语义），先止血：显示值绝不超过总大小。
            // 进度条因此永远不会超过 100%，也不会出现「下了 5.76MB 但文件只有 4.76MB」的惊悚数字。
            long safeDone = done;
            if (total.HasValue && total.Value > 0 && safeDone > total.Value)
                safeDone = total.Value;
            if (safeDone < 0) safeDone = 0;

            progress.Report(new DownloadProgress
            {
                Done = safeDone,
                Total = total ?? 0,
                Speed = speed,
                Phase = phase,
            });
        }

        /// <summary>
        /// 从磁盘上的续传元数据（<c>.qmeta</c>）读回**已下载字节数**。
        ///
        /// <para>【为什么需要】2026-10-22：任务快照里记的 <c>Done</c> 可能不准
        /// （例如"失败当暂停"重试时新建的行，进度没继承 → 快照写回 0）。
        /// 用户看到的就是"明明已经下了 10MB，任务页却显示 0.0%"，
        /// 还会以为分片丢了、想重新下。</para>
        ///
        /// <para>续传的**真实**进度只存在磁盘的 .qmeta 里（每个分片写了多少字节），
        /// 所以界面层恢复任务时应该以它为准。</para>
        ///
        /// <returns>已下载字节数；读不到（没 meta / 解析失败）返回 -1。</returns>
        public static long ReadDownloadedBytes(string dest, string partsRoot = null)
        {
            try
            {
                ResolvePaths(dest, partsRoot, out _, out string metaPath);
                var plan = LoadPlan(metaPath);
                if (plan == null || plan.Parts == null) return -1;
                long sum = 0;
                foreach (var p in plan.Parts)
                    sum += p.W > 0 ? p.W : 0;

                // 【2026-12-14 账本校准】qmeta 的 W 是"分片写入账本"，可能与目标文件
                // 真实长度严重脱节（实测 372MB vs 71MB）。用目标文件真实长度封顶，
                // 让 UI 快照恢复/预填显示真实进度而不是虚高的 99.6%；
                // 未合并分片可补的那一段已体现在 W 里，封顶后仍不会低估太多。
                long merged = 0;
                try
                {
                    if (File.Exists(dest))
                    {
                        merged = new FileInfo(dest).Length;
                        if (plan.Total > 0 && merged > plan.Total) merged = plan.Total;
                    }
                }
                catch { }
                if (merged > 0 && sum > merged) return merged;
                return sum;
            }
            catch
            {
                return -1;
            }
        }

        // ---------------- sidecar 续传元数据（简单文本格式，无 JSON 依赖） ----------------

        private static DownloadPlan LoadPlan(string metaPath)
        {
            try
            {
                var lines = File.ReadAllLines(metaPath);
                if (lines.Length < 2)
                    return null;
                long total = long.Parse(lines[0].Trim(), CultureInfo.InvariantCulture);
                int n = int.Parse(lines[1].Trim(), CultureInfo.InvariantCulture);
                if (lines.Length < 2 + n)
                    return null;
                var plan = new DownloadPlan { Total = total, Parts = new List<PartPlan>() };
                for (int i = 0; i < n; i++)
                {
                    var cols = lines[2 + i].Split(',');
                    if (cols.Length != 3)
                        return null;
                    plan.Parts.Add(new PartPlan
                    {
                        S = long.Parse(cols[0].Trim(), CultureInfo.InvariantCulture),
                        E = long.Parse(cols[1].Trim(), CultureInfo.InvariantCulture),
                        W = long.Parse(cols[2].Trim(), CultureInfo.InvariantCulture),
                    });
                }
                return plan;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 清理 <c>File.Replace</c> 可能留下的临时文件（2026-10-21 新增）。
        ///
        /// <para>【要清什么】File.Replace 的内部实现会先把**目标**重命名成
        /// <c>{目标名}~RF{随机}.TMP</c>，换上新的之后再删掉它。
        /// 删除这一步在以下情况会失败：目标被别的进程打开、杀毒软件正在扫描、
        /// 进程恰好在那一瞬间退出 —— 于是用户目录里就会躺着一个
        /// <c>xxx.mkv.qmeta~RF8db9bdf.TMP</c>。用户实测反馈过这个文件
        /// （任务页显示已完成，磁盘上却多出一个 0.15MB 的 .TMP）。</para>
        ///
        /// <para>【为什么可以安全删除】这些 ~RF*.TMP 只是替换过程的中间态，
        /// 真正的数据在 <paramref name="metaPath"/> 里已经落好了；
        /// 它们不参与续传判断（LoadPlan 只读 metaPath）。</para>
        ///
        /// <para>【为什么不删 *.tmp】<c>metaPath + ".tmp"</c> 是 SavePlan 自己正在写的
        /// 中间文件，删它会把本次写入搞坏。所以只按 <c>~RF</c> 这个特征匹配。</para>
        /// </summary>
        private static void CleanupReplaceLeftovers(string metaPath)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(metaPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

                string pattern = System.IO.Path.GetFileName(metaPath) + "~RF*.TMP";
                foreach (var f in Directory.GetFiles(dir, pattern))
                {
                    try { File.Delete(f); } catch { }   // 被占用就算了，下次还会再清
                }
            }
            catch
            {
                // 清理失败不影响下载：这只是顺手收垃圾
            }
        }

        private static void SavePlan(string metaPath, DownloadPlan plan)
        {
            // 原子写：先落 .tmp，再整体替换。
            // 这个文件每秒重写一次、且在下载中被多线程读取判断续传，
            // 直接 File.WriteAllText 有概率被读到"写了一半"的残缺内容，
            // 一旦解析失败就会丢掉已下载进度、从零开始。
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append(plan.Total.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append(plan.Parts.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var p in plan.Parts)
                {
                    sb.Append(p.S.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(p.E.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(p.W.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
                string tmp = metaPath + ".tmp";
                File.WriteAllText(tmp, sb.ToString());
                // 原子替换的写法演进：
                //
                // ① 原先是"先 Delete 再 Move"—— 两步之间有窗口：若在 Delete 之后、
                //    Move 之前断电/进程被杀，就变成既没有 .qmeta 也没有可用的 .tmp，
                //    LoadPlan 返回 null，下载器会把整个任务当成全新的、从零开始。
                // ② 于是改成 File.Replace(tmp, metaPath, null) —— 语义原子、也不产生备份。
                //    但**实测留下了垃圾文件**（用户反馈）：
                //      "B 百变星君….mkv.qmeta~RF8db9bdf.TMP"  0.15MB
                //    File.Replace 内部会先把目标重命名成 ~RFxxxx.TMP（替换的中间态），
                //    成功后删掉；一旦目标被占用/替换失败/进程在这瞬间退出，它就留下了。
                //    而外层是 catch{}，于是这个垃圾悄悄躺在用户的下载目录里 ——
                //    任务页显示已完成，磁盘上却多一个没人认识的 .TMP，很吓人。
                // ③ 现在：先尝试 File.Replace（首选，仍是最稳的原子语义），
                //    失败则退化为 Delete+Move（有极小窗口，但只发生在 Replace 失败时），
                //    并且**每次都顺手清理 metaPath 旁的 ~RF*.TMP 残留**。
                bool replaced = false;
                if (File.Exists(metaPath))
                {
                    try
                    {
                        // 备份文件参数传 null，不额外产生垃圾
                        File.Replace(tmp, metaPath, null);
                        replaced = true;
                    }
                    catch
                    {
                        // Replace 失败（目标被占用 / 跨卷 / 杀毒软件锁定等）→ 退化处理
                    }
                }
                if (!replaced)
                {
                    // 目标不存在（首次写）或 Replace 失败：直接覆盖。
                    // .NET Framework 的 File.Move 不支持 overwrite 重载，所以先删后移。
                    try { if (File.Exists(metaPath)) File.Delete(metaPath); } catch { }
                    File.Move(tmp, metaPath);
                }
                else
                {
                    // Replace 走的是"先重命名成 ~RF*.TMP 再换上"的内部路径。
                    // 正常情况它自己会清理，但上一步的失败分支、或进程在中间态退出时
                    // 可能留下残留 —— 这里主动扫一遍，把同前缀的垃圾删掉。
                    CleanupReplaceLeftovers(metaPath);
                }
            }
            catch
            {
                // 落盘失败不影响下载本身
            }
        }

        public void Dispose()
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// 给「边下边播」用的流式读取视图（仅 SegmentedFiles 模式）。
    ///
    /// 目标文件只是**已合并的连续前缀**；播放器想跳到后面时，那部分数据可能
    /// 已经下在分片文件里、但还没轮到合并。所以这里按偏移分流：
    ///   · offset &lt; 已合并字节 → 读目标文件；
    ///   · 否则找到所属分片 → 直接读该分片文件（只读到它当前写入的位置）。
    /// 读不到（还没下到 / 分片正在切换）就返回 0，由 HTTP 层等一会儿再试。
    /// </summary>
    public sealed class StreamMap : IDisposable
    {
        private readonly string _dest;
        private readonly DownloadPlan _plan;
        private readonly string _partsDir;
        private readonly long[] _merged;          // merge 线程维护的已合并字节
        private readonly object _ioGate = new object();

        private FileStream _destFs;
        private FileStream _partFs;
        private int _partIdx = -1;

        internal StreamMap(string dest, DownloadPlan plan, string partsDir, long[] merged)
        {
            _dest = dest;
            _plan = plan;
            _partsDir = partsDir;
            _merged = merged;
        }

        public string Dest { get { return _dest; } }
        public long Total { get { return _plan.Total; } }

        /// <summary>读取 offset 起的最多 count 字节；当前不可用返回 0。</summary>
        public int ReadAt(long offset, byte[] buffer, int count)
        {
            if (buffer == null || count <= 0 || offset < 0) return 0;

            // PotPlayer 可能同时开"索引/媒体"两条连接，而下面的缓存流带 Position，
            // 必须串行化。单次读只有几十~128KB，锁竞争可以忽略。
            lock (_ioGate)
            {
                if (offset >= _plan.Total) return 0;

                long merged = Interlocked.Read(ref _merged[0]);
                if (offset < merged)
                    return ReadFromDest(offset, buffer, (int)Math.Min(count, merged - offset));

                int idx = FindPart(offset);
                if (idx < 0) return 0;

                var p = _plan.Parts[idx];
                long inPart = offset - p.S;
                long written = Volatile.Read(ref p.W);
                if (inPart >= written) return 0;

                string pp = SegmentedDownloader.PartPath(_partsDir, idx);
                long onDisk;
                try { onDisk = new FileInfo(pp).Length; }
                catch { return 0; }
                long avail = Math.Min(written, onDisk) - inPart;
                if (avail <= 0) return 0;

                try
                {
                    if (_partFs == null || _partIdx != idx)
                    {
                        if (_partFs != null) { _partFs.Dispose(); _partFs = null; }
                        _partFs = new FileStream(pp, FileMode.Open, FileAccess.Read,
                                                 FileShare.ReadWrite | FileShare.Delete,
                                                 64 * 1024, FileOptions.RandomAccess);
                        _partIdx = idx;
                    }
                    _partFs.Position = inPart;
                    int n = _partFs.Read(buffer, 0, (int)Math.Min(count, avail));
                    return n > 0 ? n : 0;
                }
                catch { return 0; }
            }
        }

        private int ReadFromDest(long offset, byte[] buffer, int count)
        {
            try
            {
                if (_destFs == null)
                {
                    _destFs = new FileStream(_dest, FileMode.Open, FileAccess.Read,
                                             FileShare.ReadWrite | FileShare.Delete,
                                             64 * 1024, FileOptions.RandomAccess);
                }
                _destFs.Position = offset;
                int n = _destFs.Read(buffer, 0, count);
                return n > 0 ? n : 0;
            }
            catch { return 0; }
        }

        private int FindPart(long offset)
        {
            int lo = 0, hi = _plan.Parts.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                var p = _plan.Parts[mid];
                if (offset < p.S) hi = mid - 1;
                else if (offset > p.E) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        public void Dispose()
        {
            lock (_ioGate)
            {
                try { if (_destFs != null) _destFs.Dispose(); } catch { }
                try { if (_partFs != null) _partFs.Dispose(); } catch { }
                _destFs = null;
                _partFs = null;
                _partIdx = -1;
            }
        }
    }

    internal class PartPlan
    {
        public long S { get; set; }   // 起始（含）
        public long E { get; set; }   // 结束（含）
        // 必须是字段：串流线程要用 Volatile.Read(ref ...) 读进度，属性不能取 ref
        public long W;                // 已写入字节
    }

    internal class DownloadPlan
    {
        public long Total { get; set; }
        public List<PartPlan> Parts { get; set; }
    }

    /// <summary>
    /// 一次下载的**诊断快照** —— 供 UI 的诊断面板消费（结构化数据，不需要解析日志文本）。
    ///
    /// <para>这些指标合起来回答"速度上不去到底卡在哪"：</para>
    /// <list type="bullet">
    /// <item>活跃连接数接近上限但速度低 → 服务端限速（客户端无解）；</item>
    /// <item>活跃连接数明显偏低 → 客户端侧没把连接发出去（可优化）；</item>
    /// <item>对端 IP 只有 1 个 → DNS 没分散，慢连接抢占重连也还是同节点；</item>
    /// <item>已抢占次数偏高 → 存在长尾慢连接，抢占机制正在起作用。</item>
    /// </list>
    /// </summary>
    public class DiagnosticsSnapshot
    {
        /// <summary>任务名（文件名）。</summary>
        public string Name { get; set; }
        /// <summary>
        /// 目标文件**完整路径**。
        /// <para>为什么必须单独带一个：UI 侧要拿它把快照**精确**对到某个任务行上。
        /// 用 <see cref="Name"/> 对是错的 —— 那个名字经过 <c>PathUtil.SanitizeFileName</c>
        /// 与 <c>PathUtil.UniquePath</c> 加工，和网盘上的原始文件名（= <c>TaskItem.Name</c>）
        /// 经常不相等：同名文件已存在时会加 <c> (1)</c> 后缀，含 <c>\ / : * ? " &lt; &gt; |</c>
        /// 的会被替换成 <c>_</c>。对不上 ⇒ 连接车道永远不亮。</para>
        /// <para>完整路径在"同时下载的任务"之间天然唯一（<c>DownloadScheduler</c> 的同路径互斥
        /// 也是拿它当 key），所以做匹配键最合适。</para>
        /// </summary>
        public string Dest { get; set; }
        /// <summary>即时速度（字节/秒，EWMA 平滑值）。</summary>
        public double Speed { get; set; }
        /// <summary>当前活跃连接数。</summary>
        public int ActiveConnections { get; set; }
        /// <summary>本次任务实际启用的并发上限。</summary>
        public int WorkerCount { get; set; }
        /// <summary>已完成分片数。</summary>
        public int PartsDone { get; set; }
        /// <summary>分片总数。</summary>
        public int PartsTotal { get; set; }
        /// <summary>累计已写的字节数。</summary>
        public long DoneBytes { get; set; }
        /// <summary>文件总大小（0 = 未知）。</summary>
        public long TotalBytes { get; set; }
        /// <summary>累计抢占次数（慢连接被掐掉的次数）。</summary>
        public int PreemptedCount { get; set; }
        /// <summary>是否处于「边下边播」的合并模式。</summary>
        public bool MergeMode { get; set; }
        /// <summary>合并模式下已按序合并的字节数。</summary>
        public long MergedBytes { get; set; }
        /// <summary>对端 IP 分布描述（"1.2.3.4×120, 5.6.7.8×3"，空串 = 无样本）。</summary>
        public string PeerIps { get; set; }
        /// <summary>是否已判定为停滞。</summary>
        public bool Stalled { get; set; }
        /// <summary>快照时间。</summary>
        public DateTime Timestamp { get; set; }
    }
}

