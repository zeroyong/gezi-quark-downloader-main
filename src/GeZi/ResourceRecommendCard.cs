// GeZi —— 资源搜索页「默认推荐区」卡片绑定模型。
// 契约见 test/RECOMMEND_CONTRACT.md「F 暴露」。本文件只定义可绑定的 POCO，
// 不含下载/缓存逻辑（那部分在 ResourcesRecommendService.cs）。
namespace GeZi
{
    /// <summary>
    /// 推荐卡片。Cover 由 ResourcesRecommendService 异步下载后赋值；
    /// 失败/超时保持 null，XAML 侧用占位图兜底。
    /// </summary>
    public sealed class ResourceRecommendCard
    {
        public string Title { get; set; }
        public string Desc { get; set; }

        /// <summary>所属分类名（如「游戏资源」「软件资源」），由服务层展平时填充，UI 据此分组。</summary>
        public string Category { get; set; }
        public System.Windows.Media.ImageSource Cover { get; set; }
        public string PlatformText { get; set; }
        public string ShareUrl { get; set; }
        public string Password { get; set; }

        // 契约分工表（文件分工表一行）提到推荐卡含 HealthText；接口签名块未列出，
        // 这里补一个可绑定属性，默认 null，不影响逐字签名。
        public string HealthText { get; set; }
    }
}
