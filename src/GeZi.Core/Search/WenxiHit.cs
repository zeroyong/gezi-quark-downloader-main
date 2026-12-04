using System;

namespace GeZi.Core.Search
{
    /// <summary>
    /// 文析后端 SSE 搜索返回的单条资源（字段照 REAL_SEARCH_CONTRACT.md 契约逐字定义）。
    /// 仅保留 A 层需要的字段；后端实测没有 size/datetime/links，见契约说明。
    /// </summary>
    public sealed class WenxiHit
    {
        public string Id;
        public string Title;
        public string Url;
        public string Password;
        public string Description;
        public string DriveType;
        public string CloudName;
        public string SourceName;
        public string OpenTicket;
        public bool PoolSupported;
    }
}
