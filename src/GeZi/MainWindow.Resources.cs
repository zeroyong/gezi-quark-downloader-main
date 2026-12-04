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
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Search;

namespace GeZi
{
    /// <summary>
    /// 「资源搜索」页的界面逻辑（2026-11-11 新增；2026-11-26 接真实搜索）。
    ///
    /// <para>数据与链接检测已接真源：搜索走 <see cref="ResourcesSearchService"/>（文析 SSE），
    /// 链接检测走 <see cref="ResourceLinkChecker"/>。界面只认 <see cref="ResourceItem"/>。</para>
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>当前搜索的取消源（null 表示没有正在进行的搜索）。</summary>
        private CancellationTokenSource _resCts;

        /// <summary>搜索代次：每次启动/停止搜索自增，旧请求回来时代次不匹配就不碰 UI。</summary>
        private int _resGeneration;

        /// <summary>资源结果的绑定源。</summary>
        private readonly ObservableCollection<ResourceItem> _resItems =
            new ObservableCollection<ResourceItem>();

        /// <summary>「解析」按钮旁边那行是否已挂过事件（只挂一次）。</summary>
        private bool _resHooked;

        /// <summary>当前选中的资源平台 id（all / quark / uc / tianyi / …）。</summary>
        private string _resPlatform = "all";

        /// <summary>用户是否显式点击过平台芯片（true=用户手动选，不再自动切换）。</summary>
        private bool _resPlatformExplicitlySet = false;

        /// <summary>平台芯片的可绑定集合（图标 + 名称 + 当前结果里的命中数）。</summary>
        private readonly ObservableCollection<ResourcePlatformChip> _resPlatformChips =
            new ObservableCollection<ResourcePlatformChip>();

        /// <summary>分类推荐卡（分类一/二），由文析 catalog 接口异步加载。</summary>
        private readonly ObservableCollection<ResourceRecommendCard> _resRecCards1 =
            new ObservableCollection<ResourceRecommendCard>();
        private readonly ObservableCollection<ResourceRecommendCard> _resRecCards2 =
            new ObservableCollection<ResourceRecommendCard>();
        private bool _resRecLoaded;

        // ===== 分页限流 + 边搜边检测（2026-11-26）=====
        /// <summary>本轮向服务端请求的 limit（首次 100，滚到底每次 +100）。</summary>
        private int _resPageLimit = 100;
        /// <summary>当前关键词（加载更多复用）。</summary>
        private string _resLastKeyword = "";
        /// <summary>当前已加载并去重的全部结果（用于合并下一页）。</summary>
        private List<ResourceItem> _resLoadedAll = new List<ResourceItem>();
        /// <summary>是否正在加载更多，防止滚动事件重复触发。</summary>
        private bool _resLoadingMore;
        /// <summary>边搜边检测的取消源（新一轮搜索会取消旧的检测）。</summary>
        private CancellationTokenSource _resCheckCts;
        /// <summary>已发起检测的链接集合，避免重复检测。</summary>
        private readonly HashSet<string> _resCheckedUrls =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _resScrollHookAdded;

        /// <summary>
        /// 首次进入该页时做一次初始化（绑定数据源 + 显示输入提示，不主动搜索）。
        /// 由 <see cref="OnTabsSelectionChanged"/> 在切到本页时调用。
        /// </summary>
        private void EnsureResourcesPageReady()
        {
            if (_resHooked) return;
            _resHooked = true;

            try
            {
                if (ResList != null)
                    ResList.ItemsSource = _resItems;
                if (ResPlatformChips != null)
                    ResPlatformChips.ItemsSource = _resPlatformChips;
                if (ResRecList1 != null) ResRecList1.ItemsSource = _resRecCards1;
                if (ResRecList2 != null) ResRecList2.ItemsSource = _resRecCards2;
            }
            catch { }

            // 默认展示推荐区（而非空白搜索页），并异步加载文析 catalog。
            ShowRecommendPanel(true);
            EnsureRecommendationsLoaded();
        }

        /// <summary>切换「推荐区 / 搜索结果区」显隐。搜索时隐藏推荐，清空/失败时恢复。</summary>
        private void ShowRecommendPanel(bool show)
        {
            try
            {
                if (ResRecommendPanel != null)
                    ResRecommendPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                // 搜索结果相关的行在推荐模式下收起
                if (ResResultInfo != null)
                    ResResultInfo.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
                if (ResEmpty != null && show) ResEmpty.Visibility = Visibility.Collapsed;
                if (ResScroll != null && show) ResScroll.Visibility = Visibility.Collapsed;
                if (ResDetectBtn != null && show) ResDetectBtn.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        /// <summary>首次进入资源页时异步加载分类推荐（封面异步下载，回调在后台线程需 Dispatcher 切回）。</summary>
        private async void EnsureRecommendationsLoaded()
        {
            if (_resRecLoaded) return;
            _resRecLoaded = true;
            try
            {
                var svc = new ResourcesRecommendService();
                var cards = await svc.LoadAsync(null);
                await Dispatcher.InvokeAsync(new Action(() =>
                {
                    try
                    {
                        _resRecCards1.Clear();
                        _resRecCards2.Clear();
                        foreach (var c in cards)
                        {
                            if (string.Equals(c.Category, "软件资源", StringComparison.OrdinalIgnoreCase)
                                || ((c.Category ?? "").Contains("软件")))
                                _resRecCards2.Add(c);
                            else
                                _resRecCards1.Add(c);
                        }
                        if (ResRecCat1Title != null && _resRecCards1.Count > 0)
                            ResRecCat1Title.Text = "游戏资源";
                        Log("[资源] 已加载推荐 " + cards.Count + " 条");
                    }
                    catch (Exception ex) { Log("[资源] 填充推荐失败: " + ex.Message); }
                }));
            }
            catch (Exception ex)
            {
                Log("[资源] 加载推荐失败: " + ex.Message);
                await Dispatcher.InvokeAsync(new Action(() =>
                {
                    if (ResRecCat1Title != null) ResRecCat1Title.Text = "热门资源（加载失败，请稍后重试）";
                }));
            }
        }

        /// <summary>点击推荐卡：复用 OpenResource 把真链送到下载页解析。</summary>
        private void OnResRecommendClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var fe = sender as FrameworkElement;
                var card = fe != null ? fe.DataContext as ResourceRecommendCard : null;
                if (card == null || string.IsNullOrEmpty(card.ShareUrl))
                {
                    ShowDownloadHint("这条推荐没有可用链接。");
                    return;
                }
                var item = new ResourceItem
                {
                    Title = card.Title,
                    Desc = card.Desc,
                    ShareUrl = card.ShareUrl,
                    Passcode = card.Password,
                    Health = LinkHealth.Unknown,
                    PlatformId = ResourcesSearchService.MapDriveType(
                        string.IsNullOrEmpty(card.PlatformText) ? "quark" : card.PlatformText),
                };
                OpenResource(item);
            }
            catch (Exception ex)
            {
                ShowDownloadHint("打开推荐失败：" + ex.Message);
            }
        }

        // ==================== 搜索 ====================

        /// <summary>最近搜索快捷标签：点一下把关键词填入搜索框并搜。</summary>
        private void OnResQuickSearch(object sender, RoutedEventArgs e)
        {
            try
            {
                var btn = sender as Button;
                string kw = btn != null ? btn.Content as string : null;
                if (string.IsNullOrEmpty(kw)) return;
                if (ResSearchBox != null) ResSearchBox.Text = kw;
                RunSearch();
            }
            catch { }
        }

        private void OnResSearchClick(object sender, RoutedEventArgs e)
        {
            // 搜索中再点一次 = 停止：取消令牌 + 递增代次，让旧请求回来时不碰 UI。
            if (_resCts != null)
            {
                _resGeneration++;
                try { _resCts.Cancel(); } catch { }
                try { ResSearchBtn.Content = "搜索"; } catch { }
                if (ResResultInfo != null) ResResultInfo.Text = "搜索已停止";
                return;
            }
            RunSearch();
        }

        private void OnResSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                RunSearch();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                OnResSearchClear(null, null);
            }
        }

        private void OnResSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            try
            {
                if (ResSearchClearBtn == null || ResSearchBox == null) return;
                bool has = !string.IsNullOrEmpty(ResSearchBox.Text);
                ResSearchClearBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            }
            catch { }
        }

        private void OnResSearchClear(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_resCts != null)
                {
                    _resGeneration++;
                    try { _resCts.Cancel(); } catch { }
                    _resCts = null;
                }
                if (ResSearchBox != null) ResSearchBox.Text = "";
                if (ResSearchClearBtn != null) ResSearchClearBtn.Visibility = Visibility.Collapsed;
                if (ResSearchBtn != null) ResSearchBtn.Content = "搜索";
                // 清空 = 回到推荐页，不再发起一次空词全局搜索
                _resItems.Clear();
                _resPlatformChips.Clear();
                ShowRecommendPanel(true);
                if (ResSearchBox != null) ResSearchBox.Focus();
            }
            catch { }
        }

        /// <summary>点击平台芯片：CommandParameter 里带平台 id，本地筛选已有结果（不重新搜索）。</summary>
        private void OnResPlatformChipClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var btn = sender as Button;
                string id = btn != null ? btn.CommandParameter as string : null;
                if (string.IsNullOrEmpty(id)) return;
                if (string.Equals(id, _resPlatform, StringComparison.OrdinalIgnoreCase)) return;
                _resPlatform = id;
                _resPlatformExplicitlySet = true; // 用户显式选择，后续不再自动切换
                
                // 本地筛选已加载的结果，不重新发起搜索
                if (_resLoadedAll != null && _resLoadedAll.Count > 0)
                {
                    var shown = ResourcesSearchService.FilterByPlatform(_resLoadedAll, _resPlatform);
                    RefreshResList(shown);
                    RefreshResPlatformChips(_resLoadedAll);
                    
                    if (ResResultInfo != null)
                    {
                        ResResultInfo.Text = "共 " + shown.Count + " 个结果 · "
                            + ResPlatformDisplayName(_resPlatform)
                            + (_resLastKeyword.Length > 0 ? " · 关键词「" + _resLastKeyword + "」" : "")
                            + " · 上滑加载更多";
                    }
                }
            }
            catch { }
        }

        /// <summary>当前选中的平台 id（由平台芯片点击设置）。</summary>
        private string SelectedResPlatform()
        {
            return string.IsNullOrEmpty(_resPlatform) ? "all" : _resPlatform;
        }

        /// <summary>
        /// 根据当前结果重建平台芯片（数量本地统计、只显示有结果的平台、保持选中态）。
        /// 对齐文析 resource_search_page.dart:993-996 的语义。
        /// </summary>
        private void RefreshResPlatformChips(IList<ResourceItem> results)
        {
            try
            {
                var chips = ResourcePlatforms.Build(results, _resPlatform);
                _resPlatformChips.Clear();
                foreach (var c in chips) _resPlatformChips.Add(c);
            }
            catch { }
        }

        /// <summary>平台 id → 界面中文名（结果条用）。</summary>
        private static string ResPlatformDisplayName(string plat)
        {
            if (string.IsNullOrEmpty(plat)) return "全部平台";
            switch (plat.ToLowerInvariant())
            {
                case "all": return "全部平台";
                case "uc": return "UC";
                case "tianyi": return "天翼";
                case "115": return "115";
                case "xunlei": return "迅雷";
                case "pikpak": return "PikPak";
                case "baidu": return "百度";
                case "ali": return "阿里";
                case "123": return "123";
                default: return "夸克";
            }
        }

        /// <summary>
        /// 执行一次真实搜索并把结果铺到列表（文析 SSE，经 ResourcesSearchService）。
        /// 用 generation 防旧请求覆盖新 UI；取消时按钮/状态由停止入口与 finally 复位。
        /// </summary>
        private async void RunSearch()
        {
            int gen = ++_resGeneration;
            if (_resCts != null)
            {
                try { _resCts.Cancel(); } catch { }
            }
            var cts = new CancellationTokenSource();
            _resCts = cts;

            string kw = ResSearchBox != null ? (ResSearchBox.Text ?? "").Trim() : "";
            string plat = SelectedResPlatform();

            try
            {
                try
                {
                    if (ResSearchBtn != null) ResSearchBtn.Content = "停止";
                    // 搜索时隐藏推荐区，露出进度行与结果区
                    ShowRecommendPanel(false);
                    if (ResResultInfo != null)
                    {
                        ResResultInfo.Visibility = Visibility.Visible;
                        ResResultInfo.Text = "正在搜索…";
                    }
                    // 让用户看到进度行：搜索期间不在空态页上
                    if (ResEmpty != null) ResEmpty.Visibility = Visibility.Collapsed;
                    if (ResScroll != null) ResScroll.Visibility = Visibility.Visible;
                }
                catch { }

                _resLastKeyword = kw;
                // 新搜索重置显式选择标记，允许首次自动切换
                _resPlatformExplicitlySet = false;
                
                if (_resCheckCts != null) { try { _resCheckCts.Cancel(); } catch { } }
                _resCheckCts = new CancellationTokenSource();
                _resCheckedUrls.Clear();
                EnsureResScrollHook();

                var svc = new ResourcesSearchService();
                var all = await svc.SearchAllAsync(kw, cts.Token, n =>
                {
                    try
                    {
                        // 每平台最多 100 条：既省带宽/内存，也避免单平台霸屏。
                        var snap = ResourcesSearchService.CapPerPlatform(svc.CurrentSnapshot(), 100);
                        var ignored = Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (gen != _resGeneration) return;
                            if (ResResultInfo != null)
                                ResResultInfo.Text = "正在搜索，已找到 " + n + " 条…";
                            _resLoadedAll = snap;
                            
                            // 如果当前是"全部"平台且用户未显式选择，自动切换到结果最多的平台
                            string effectivePlat = plat;
                            if (string.Equals(plat, "all", StringComparison.OrdinalIgnoreCase) && !_resPlatformExplicitlySet)
                            {
                                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                                foreach (var r in snap)
                                {
                                    string id = string.IsNullOrEmpty(r.PlatformId) ? "quark" : r.PlatformId;
                                    int n;
                                    counts.TryGetValue(id, out n);
                                    counts[id] = n + 1;
                                }
                                if (counts.Count > 0)
                                {
                                    effectivePlat = counts.OrderByDescending(x => x.Value).First().Key;
                                    _resPlatform = effectivePlat;
                                }
                            }
                            
                            var shown = ResourcesSearchService.FilterByPlatform(snap, effectivePlat);
                            RefreshResList(shown);
                            RefreshResPlatformChips(snap);
                            // 边搜边检测：对新增结果异步探测链接，不阻塞结果展示
                            KickBackgroundCheck(snap, _resCheckCts.Token);
                        }));
                    }
                    catch { }
                }, _resPageLimit);

                // 旧请求回来了：它已被新一轮取代，绝不能碰 UI
                if (gen != _resGeneration || cts.IsCancellationRequested) return;

                var capped = ResourcesSearchService.CapPerPlatform(all, 100);
                _resLoadedAll = capped;
                
                // 如果当前是"全部"平台且用户未显式选择，自动切换到结果最多的平台
                string effectivePlat = plat;
                if (string.Equals(plat, "all", StringComparison.OrdinalIgnoreCase) && !_resPlatformExplicitlySet)
                {
                    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in capped)
                    {
                        string id = string.IsNullOrEmpty(r.PlatformId) ? "quark" : r.PlatformId;
                        int n;
                        counts.TryGetValue(id, out n);
                        counts[id] = n + 1;
                    }
                    if (counts.Count > 0)
                    {
                        effectivePlat = counts.OrderByDescending(x => x.Value).First().Key;
                        _resPlatform = effectivePlat; // 更新内部状态
                    }
                }
                
                var finalList = ResourcesSearchService.FilterByPlatform(capped, effectivePlat);
                RefreshResList(finalList);
                RefreshResPlatformChips(capped);
                KickBackgroundCheck(capped, _resCheckCts.Token);

                bool empty = finalList.Count == 0;
                if (ResResultInfo != null)
                {
                    if (empty)
                        ResResultInfo.Text = "没有找到相关资源";
                    else
                        ResResultInfo.Text = "共 " + finalList.Count + " 个结果 · "
                            + ResPlatformDisplayName(effectivePlat)
                            + (kw.Length > 0 ? " · 关键词「" + kw + "」" : "")
                            + " · 上滑加载更多";
                }
                if (empty && ResEmptyHint != null) ResEmptyHint.Text = "换个关键词或平台再试试";

                Log("[资源] 搜索「" + kw + "」平台=" + plat + " limit=" + _resPageLimit + " → " + finalList.Count + " 条");
            }
            catch (OperationCanceledException)
            {
                return; // 用户停止/新一轮取代，直接退出（finally 仍会按代次决定是否复位）
            }
            catch (Exception ex)
            {
                if (gen != _resGeneration) return;
                Log("[资源] 搜索失败: " + ex.Message);
                ShowDownloadHint("搜索失败：" + ex.Message + "（可稍后重试）");
                if (ResResultInfo != null) ResResultInfo.Text = "搜索失败";
                if (ResEmptyHint != null) ResEmptyHint.Text = "搜索失败：" + ex.Message;
                if (ResEmpty != null) ResEmpty.Visibility = Visibility.Visible;
                if (ResScroll != null) ResScroll.Visibility = Visibility.Collapsed;
                if (ResDetectBtn != null) ResDetectBtn.Visibility = Visibility.Collapsed;
                ShowRecommendPanel(true); // 失败时退回推荐页，不让用户对着空白
            }
            finally
            {
                // 只有当前代次才复位；旧请求不能把新一轮的按钮/取消源清掉
                if (gen == _resGeneration)
                {
                    try { if (ResSearchBtn != null) ResSearchBtn.Content = "搜索"; } catch { }
                    _resCts = null;
                }
            }
        }

        /// <summary>用给定列表刷新结果列表（清+填），按 SharedAt 降序（最新优先）。</summary>
        private void RefreshResList(List<ResourceItem> list)
        {
            try
            {
                _resItems.Clear();
                // 按 SharedAt 降序排列（最新优先），无时间的排最后
                var sorted = list.OrderByDescending(x => x.SharedAt).ToList();
                foreach (var it in sorted) _resItems.Add(it);
                bool empty = list.Count == 0;
                if (ResEmpty != null) ResEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                if (ResScroll != null) ResScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                if (ResDetectBtn != null) ResDetectBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            }
            catch { }
        }

        /// <summary>
        /// 边搜边检测：对列表中 Health=Unknown 且未检测过的链接，并发 3 异步探测，
        /// 完成后只更新那一条的 Health（Dispatcher 切回 UI），不阻塞结果展示。
        /// </summary>
        private void KickBackgroundCheck(List<ResourceItem> items, CancellationToken ct)
        {
            if (items == null || items.Count == 0) return;
            var targets = new List<ResourceItem>();
            foreach (var it in items)
            {
                if (it == null || it.Health != LinkHealth.Unknown
                    || string.IsNullOrEmpty(it.ShareUrl)) continue;
                lock (_resCheckedUrls)
                {
                    if (_resCheckedUrls.Contains(it.ShareUrl)) continue;
                    _resCheckedUrls.Add(it.ShareUrl);
                }
                targets.Add(it);
            }
            if (targets.Count == 0) return;

            Task.Run(async () =>
            {
                using (var gate = new SemaphoreSlim(3))
                {
                    var tasks = new List<Task>();
                    foreach (var it in targets)
                    {
                        if (ct.IsCancellationRequested) break;
                        tasks.Add(CheckOneBackground(it, gate, ct));
                    }
                    try { await Task.WhenAll(tasks); } catch { }
                }
            });
        }

        private async Task CheckOneBackground(ResourceItem item, SemaphoreSlim gate, CancellationToken ct)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var h = await ResourceLinkChecker.CheckAsync(item.ShareUrl, item.Passcode, ct)
                    .ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                var ui = ToUiHealth(h);
                if (ui == item.Health) return;
                // 更新该条状态并刷新绑定（计算属性需重建项）
                var ignored = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        item.Health = ui;
                        int idx = _resItems.IndexOf(item);
                        if (idx >= 0)
                        {
                            _resItems[idx] = item; // ObservableCollection 同引用替换触发刷新
                        }
                    }
                    catch { }
                }));
            }
            catch (OperationCanceledException) { }
            catch { /* 检测失败保持 Unknown，不影响结果展示 */ }
            finally { gate.Release(); }
        }

        /// <summary>给结果 ScrollViewer 挂一次滚动到底检测，触发加载更多。</summary>
        private void EnsureResScrollHook()
        {
            if (_resScrollHookAdded || ResScroll == null) return;
            _resScrollHookAdded = true;
            ResScroll.ScrollChanged += (s, e) =>
            {
                if (_resLoadingMore || _resCts != null) return; // 正在搜索或加载时不重复触发
                if (string.IsNullOrEmpty(_resLastKeyword)) return;
                var sv = s as ScrollViewer;
                if (sv == null) return;
                double Bottom = e.VerticalOffset + e.ViewportHeight;
                if (sv.ScrollableHeight <= 0 || Bottom < sv.ScrollableHeight - 120) return;
                // 未到真正底部时不触发，避免误判
                LoadMoreRes();
            };
        }

        /// <summary>滚动到底：limit +100 重新搜索，把新结果与已加载结果合并追加。</summary>
        private async void LoadMoreRes()
        {
            if (_resLoadingMore || string.IsNullOrEmpty(_resLastKeyword)) return;
            _resLoadingMore = true;
            string kw = _resLastKeyword;
            string plat = SelectedResPlatform();
            int gen = _resGeneration;
            int nextLimit = _resPageLimit + 100;
            try
            {
                if (ResResultInfo != null) ResResultInfo.Text = "正在加载更多…";
                var svc = new ResourcesSearchService();
                var page = await svc.SearchAllAsync(kw, CancellationToken.None, null, nextLimit);
                if (gen != _resGeneration) return; // 期间发起了新搜索，放弃
                var merged = ResourcesSearchService.MergePages(_resLoadedAll, page);
                var capped = ResourcesSearchService.CapPerPlatform(merged, 100 * (nextLimit / 100));
                _resLoadedAll = capped;
                _resPageLimit = nextLimit;
                
                // 如果当前是"全部"平台，自动切换到结果最多的平台
                string effectivePlat = plat;
                if (string.Equals(plat, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in capped)
                    {
                        string id = string.IsNullOrEmpty(r.PlatformId) ? "quark" : r.PlatformId;
                        int n;
                        counts.TryGetValue(id, out n);
                        counts[id] = n + 1;
                    }
                    if (counts.Count > 0)
                    {
                        effectivePlat = counts.OrderByDescending(x => x.Value).First().Key;
                        _resPlatform = effectivePlat;
                    }
                }
                
                var shown = ResourcesSearchService.FilterByPlatform(capped, effectivePlat);
                RefreshResList(shown);
                RefreshResPlatformChips(capped);
                if (ResResultInfo != null)
                    ResResultInfo.Text = "共 " + shown.Count + " 个结果 · 上滑加载更多";
                Log("[资源] 加载更多 → limit=" + nextLimit + " 共 " + shown.Count + " 条");
            }
            catch (Exception ex)
            {
                Log("[资源] 加载更多失败: " + ex.Message);
                ShowDownloadHint("加载更多失败：" + ex.Message);
            }
            finally { _resLoadingMore = false; }
        }

        /// <summary>把 Core 层的三态映射到 UI 层的 <see cref="LinkHealth"/>。</summary>
        private static LinkHealth ToUiHealth(LinkHealthEx h)
        {
            switch (h)
            {
                case LinkHealthEx.Ok: return LinkHealth.Ok;
                case LinkHealthEx.Unknown: return LinkHealth.Unknown;
                default: return LinkHealth.Bad;
            }
        }

        /// <summary>「重新检测」：并发 3 逐条真检测分享链接，进度写到结果行，完成后按健康度排序。</summary>
        private async void OnResDetectLinks(object sender, RoutedEventArgs e)
        {
            var snapshot = new List<ResourceItem>(_resItems);
            int total = snapshot.Count;
            if (total == 0) return;

            if (ResDetectBtn != null) ResDetectBtn.IsEnabled = false;
            if (ResResultInfo != null) ResResultInfo.Text = "正在检测 0/" + total;

            try
            {
                var gate = new SemaphoreSlim(3);
                int done = 0;

                var tasks = new List<Task>();
                foreach (var it in snapshot)
                {
                    // 闭包捕获局部变量 done，用 Interlocked 原子递增；不用 ref（不能跨 await 传）
                    tasks.Add(CheckOneResLink(it, gate, total, () => Interlocked.Increment(ref done)));
                }
                await Task.WhenAll(tasks);

                // 强制刷新绑定（Health 相关是计算属性，改完要重建项）
                _resItems.Clear();
                foreach (var it in snapshot) _resItems.Add(it);

                // 按"有效 → 无法检测 → 失效"排序，与文析助手一致
                var sorted = new List<ResourceItem>(snapshot);
                sorted.Sort((a, b) =>
                {
                    int ra = a.Health == LinkHealth.Ok ? 0 : (a.Health == LinkHealth.Unknown ? 1 : 2);
                    int rb = b.Health == LinkHealth.Ok ? 0 : (b.Health == LinkHealth.Unknown ? 1 : 2);
                    return ra.CompareTo(rb);
                });
                _resItems.Clear();
                foreach (var it in sorted) _resItems.Add(it);

                if (ResResultInfo != null) ResResultInfo.Text = "已检测 " + total + " 条链接";
                Log("[资源] 已重新检测 " + total + " 条链接");
            }
            catch (Exception ex)
            {
                Log("[资源] 检测失败: " + ex.Message);
                ShowDownloadHint("链接检测失败：" + ex.Message + "（可稍后重试）");
                if (ResResultInfo != null) ResResultInfo.Text = "检测失败";
            }
            finally
            {
                if (ResDetectBtn != null) ResDetectBtn.IsEnabled = true;
            }
        }

        /// <summary>单条检测：占并发槽 → 调 C → 写回 Health → 回 UI 线程更新进度。</summary>
        private async Task CheckOneResLink(ResourceItem item, SemaphoreSlim gate,
            int total, Func<int> counter)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                LinkHealthEx h;
                try
                {
                    h = await ResourceLinkChecker.CheckAsync(
                        item.ShareUrl, item.Passcode, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 401/403/429/超时/异常一律 Unknown，绝不判成 Bad
                    h = LinkHealthEx.Unknown;
                }
                item.Health = ToUiHealth(h);
            }
            finally
            {
                gate.Release();
            }

            int n = counter();
            try
            {
                // 故意不等待：进度刷新走 UI 队列异步执行，不阻塞检测任务
                var ignored = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ResResultInfo != null)
                        ResResultInfo.Text = "正在检测 " + n + "/" + total;
                }));
            }
            catch { }
        }

        // ==================== 行交互 ====================

        /// <summary>悬停该行时淡入右侧操作按钮（与解析历史的星标同一做法）。</summary>
        private void OnResRowEnter(object sender, MouseEventArgs e)
        {
            FadeResRowActions(sender as DependencyObject, 1.0);
        }

        private void OnResRowLeave(object sender, MouseEventArgs e)
        {
            FadeResRowActions(sender as DependencyObject, 0.0);
        }

        private static void FadeResRowActions(DependencyObject row, double to)
        {
            try
            {
                var grid = row as Grid;
                if (grid == null) return;
                // 操作区是该行 Grid 的第 3 列（index 2）里的 StackPanel，名字固定
                StackPanel actions = null;
                foreach (var child in grid.Children)
                {
                    var sp = child as StackPanel;
                    if (sp != null && ReferenceEquals(sp.Name, "ResRowActions"))
                    {
                        actions = sp;
                        break;
                    }
                    // Name 在同一模板里会重名，改用 Tag 不行 —— 这里退化为"最后一个 StackPanel"
                    if (sp != null) actions = sp;
                }
                if (actions == null) return;
                var anim = new DoubleAnimation
                {
                    To = to,
                    Duration = TimeSpan.FromMilliseconds(120),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                };
                actions.BeginAnimation(UIElement.OpacityProperty, anim);
            }
            catch { }
        }

        /// <summary>点整行 = 解析该资源（等同右侧「解析」按钮）。</summary>
        private void OnResRowClick(object sender, MouseButtonEventArgs e)
        {
            try
            {
                // 点在按钮上时不重复触发（按钮自己会处理）
                var src = e.OriginalSource as DependencyObject;
                if (FindAncestor<Button>(src) != null) return;

                var fe = sender as FrameworkElement;
                var item = fe != null ? fe.DataContext as ResourceItem : null;
                if (item != null) OpenResource(item);
            }
            catch { }
        }

        /// <summary>右侧「解析」按钮。</summary>
        private void OnResOpenShare(object sender, RoutedEventArgs e)
        {
            try
            {
                var fe = sender as FrameworkElement;
                var item = fe != null ? fe.DataContext as ResourceItem : null;
                if (item != null) OpenResource(item);
            }
            catch { }
        }

        /// <summary>右侧「复制链接」按钮。</summary>
        private void OnResCopyLink(object sender, RoutedEventArgs e)
        {
            try
            {
                var fe = sender as FrameworkElement;
                var item = fe != null ? fe.DataContext as ResourceItem : null;
                if (item == null || string.IsNullOrEmpty(item.ShareUrl)) return;

                Clipboard.SetText(item.ShareUrl);
                Log("[资源] 已复制链接：" + item.ShareUrl);
            }
            catch (Exception ex)
            {
                Log("[资源] 复制失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 把资源送到「下载」页并解析 —— 这是本页与主流程的衔接点。
        ///
        /// <para>【为什么不是直接下载】资源是"分享链接"，要先解析出目录、
        /// 让用户勾选文件、选目录，才能下。直接开始下载等于替用户做了没授权过的决定。
        /// 所以这里只做"填好链接 + 切页 + 触发解析"，剩下的交给已有的下载流程。</para>
        /// </summary>
        private void OpenResource(ResourceItem item)
        {
            try
            {
                if (item == null || string.IsNullOrEmpty(item.ShareUrl))
                {
                    Log("[资源] 这条没有可用链接");
                    return;
                }
                if (item.Health == LinkHealth.Bad)
                {
                    AppDialog.Show(this, "链接已失效",
                        "这条资源的分享链接检测为**已失效**（可能被取消或文件已删）。\n"
                        + "建议换一条结果试试。",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // 保证下载页处于"分享链接"模式，否则填进去也看不见
                try
                {
                    if (ShareModeRadio != null) ShareModeRadio.IsChecked = true;
                }
                catch { }

                // 切到下载页（索引 0）
                try { Tabs.SelectedIndex = TabDownload; } catch { }

                // 填链接并触发解析（复用已有入口，不重复实现平台判断）
                try
                {
                    if (LinkBox != null) LinkBox.Text = item.ShareUrl;
                    if (!string.IsNullOrEmpty(item.Passcode) && PassBox != null)
                        PassBox.Text = item.Passcode;
                }
                catch { }

                Log("[资源] 打开资源：" + item.Title + " → " + item.ShareUrl);
                try { OnParseClick(this, null); } catch { }
            }
            catch (Exception ex)
            {
                Log("[资源] 打开失败: " + ex.Message);
            }
        }
    }
}
