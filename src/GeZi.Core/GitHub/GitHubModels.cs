using System;
using System.Collections.Generic;

namespace GeZi.Core.GitHub
{
    /// <summary>GitHub 仓库信息（对应 YunX GitHubModels.kt 的 GitHubRepo，L31-52）。</summary>
    public sealed class GitHubRepo
    {
        public string Name { get; set; }
        public string FullName { get; set; }
        public string Description { get; set; }
        public string DefaultBranch { get; set; }
        public string UpdatedAt { get; set; }
    }

    /// <summary>Release 资产附件（API 的 asset，downloadUrl 对应 browser_download_url）。</summary>
    public sealed class GitHubAsset
    {
        public string Name { get; set; }
        public string DownloadUrl { get; set; }
        public long Size { get; set; }
        public string ContentType { get; set; }
        public string UpdatedAt { get; set; }
    }

    /// <summary>GitHub Release（对应 GitHubModels.kt L67-77）。</summary>
    public sealed class GitHubRelease
    {
        public string TagName { get; set; }
        public string Name { get; set; }
        public string PublishedAt { get; set; }
        public bool Prerelease { get; set; }
        public List<GitHubAsset> Assets { get; set; }
        /// <summary>GitHub 自动生成的 Source code (zip) 地址（api.github.com，下载前需转 codeload）。</summary>
        public string ZipballUrl { get; set; }
        /// <summary>GitHub 自动生成的 Source code (tar.gz) 地址（api.github.com，下载前需转 codeload）。</summary>
        public string TarballUrl { get; set; }
    }

    /// <summary>
    /// GitHub git tree 里的一个条目（对应 GET /repos/{owner}/{repo}/git/trees/{sha} 的 tree[]）。
    /// type 取值："tree"=目录、"blob"=文件；size 仅 blob 有意义（字节）。
    /// </summary>
    public sealed class GitHubTreeEntry
    {
        public string path;
        public string type;
        public string sha;
        public long size;
    }

    /// <summary>链接解析结果三态（对应 GitHubLinkType sealed class，L27-36）。</summary>
    public sealed class GitHubLink
    {
        public GitHubLinkType Type { get; set; }
        public string Owner { get; set; }
        public string Repo { get; set; }
        public string SubPath { get; set; }
        public string Url { get; set; }
        public string FileName { get; set; }
    }

    /// <summary>解析结果类型枚举，优先级 DirectFile &gt; Repository &gt; Account。</summary>
    public enum GitHubLinkType
    {
        DirectFile,
        Repository,
        Account,
        None
    }
}
