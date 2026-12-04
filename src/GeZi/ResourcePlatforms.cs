// GeZi —— 夸克网盘下载器 (Quark netdisk downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace GeZi
{
    /// <summary>
    /// 资源搜索页的「平台芯片」条目（2026-11-21 新增，复刻文析的资源搜索页）。
    ///
    /// <para>【对齐文析】文析的芯片数量是**当前搜索结果按平台本地统计**出来的
    ///（resource_search_page.dart:993-996），不是预配置常量；只显示结果里出现过的平台，
    /// 并按优先级排序。这里照搬同样的语义。</para>
    /// </summary>
    public sealed class ResourcePlatformChip : INotifyPropertyChanged
    {
        private int _count;
        private bool _selected;

        /// <summary>平台 id（all / quark / uc / tianyi / xunlei / 115 / pikpak / baidu / ali / 123）。</summary>
        public string PlatformId { get; set; }

        /// <summary>芯片显示名。</summary>
        public string Label { get; set; }

        /// <summary>该平台在当前结果里的命中数量。</summary>
        public int Count
        {
            get { return _count; }
            set { if (_count != value) { _count = value; OnChanged(); OnChanged(nameof(CountText)); } }
        }

        /// <summary>芯片上的数字文本（"全部 749" 里的 749）。</summary>
        public string CountText { get { return Count.ToString(); } }

        /// <summary>平台图标；"全部"没有图标。</summary>
        public BitmapImage Icon { get; set; }

        /// <summary>是否选中（单选，用来驱动高亮）。</summary>
        public bool IsSelected
        {
            get { return _selected; }
            set { if (_selected != value) { _selected = value; OnChanged(); } }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged([CallerMemberName] string name = null)
        {
            try { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); } catch { }
        }
    }

    /// <summary>
    /// 资源搜索页平台芯片集合的构建与统计（复刻文析 orderedClouds + 本地计数）。
    /// </summary>
    internal static class ResourcePlatforms
    {
        /// <summary>默认平台优先级（对齐文析 ResourceSearch.defaultCloudPriority 的主要项）。</summary>
        private static readonly string[] Priority =
        {
            "all", "quark", "uc", "tianyi", "115", "xunlei",
            "pikpak", "baidu", "ali", "123",
        };

        private static readonly Dictionary<string, string> Labels =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "all", "全部" }, { "quark", "夸克" }, { "uc", "UC" },
                { "tianyi", "天翼" }, { "115", "115" }, { "xunlei", "迅雷" },
                { "pikpak", "PikPak" }, { "baidu", "百度" }, { "ali", "阿里" },
                { "123", "123" },
            };

        /// <summary>从 pack URI 加载平台图标（缺图返回 null，不影响芯片显示）。</summary>
        private static BitmapImage LoadIcon(string id)
        {
            if (string.Equals(id, "all", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var uri = new Uri("pack://application:,,,/Resources/PlatformIcons/" + id + ".png",
                    UriKind.Absolute);
                var img = new BitmapImage();
                img.BeginInit();
                img.UriSource = uri;
                img.DecodePixelWidth = 20;
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 按当前结果统计各平台数量，生成芯片列表（只显示有结果的平台 + "全部"）。
        /// </summary>
        public static ObservableCollection<ResourcePlatformChip> Build(IList<ResourceItem> results, string selectedId)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in results)
            {
                string id = string.IsNullOrEmpty(r.PlatformId) ? "quark" : r.PlatformId;
                int n;
                counts.TryGetValue(id, out n);
                counts[id] = n + 1;
            }

            var list = new ObservableCollection<ResourcePlatformChip>();
            foreach (string id in Priority)
            {
                if (!string.Equals(id, "all", StringComparison.OrdinalIgnoreCase)
                    && !counts.ContainsKey(id))
                    continue;   // 文析：不显示 0 个结果的平台

                string label;
                if (!Labels.TryGetValue(id, out label)) label = id;

                list.Add(new ResourcePlatformChip
                {
                    PlatformId = id,
                    Label = label,
                    Count = string.Equals(id, "all", StringComparison.OrdinalIgnoreCase)
                        ? results.Count : counts[id],
                    Icon = LoadIcon(id),
                    IsSelected = string.Equals(id, selectedId ?? "all", StringComparison.OrdinalIgnoreCase),
                });
            }
            return list;
        }
    }
}
