using System.Collections.Generic;

namespace GeZi.Core.Search
{
    /// <summary>
    /// 文析分类推荐接口 GET /api/v1/resources/catalog 返回的单条资源。
    /// 字段照 test/RECOMMEND_CONTRACT.md「接口契约 E」逐字定义。
    /// </summary>
    public sealed class WenxiCatalogItem
    {
        public string Title;
        public string Description;
        public string CoverUrl;
        public string ShareUrl;
        public string Password;
        public string Category;
        public string CloudName;
        public string DriveType;
    }

    /// <summary>
    /// 一个分类下的推荐资源分组：分类名 + 该分类的资源列表。
    /// 契约见 test/RECOMMEND_CONTRACT.md「接口契约 E」。
    /// </summary>
    public sealed class WenxiCatalogGroup
    {
        public string CategoryName;
        public List<WenxiCatalogItem> Items;
    }
}
