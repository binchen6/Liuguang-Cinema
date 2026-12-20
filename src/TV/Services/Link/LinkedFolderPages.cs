using TV.Models;

namespace TV.Services.Link;

/// <summary>One read-only folder on one authenticated phone. Never merge a
/// later page from a different owner, even if its title and ID still match.</summary>
internal sealed class LinkedFolderPages(VodItem folder)
{
    internal VodItem Folder { get; } = folder;
    internal List<VodItem> Rows { get; } = [];
    internal int Next { get; private set; } = 1;
    internal double Offset { get; set; }

    internal IReadOnlyList<VodItem> Append(CmsResponse response, int page)
    {
        if (Next != page || page < 1 || response.Page != 0 && response.Page != page ||
            !Folder.LinkedFolder || !Folder.FromLinkedDevice ||
            Folder.LinkedCatalogSession == null || Folder.LinkedSiteDigest == null ||
            !LinkCatalog.Handle(Folder.Id,LinkCatalog.Folder) || !response.FromLinkedDevice ||
            response.List.Any(item => !item.FromLinkedDevice || item.SiteKey != Folder.SiteKey ||
                item.LinkedSiteDigest != Folder.LinkedSiteDigest ||
                !ReferenceEquals(item.LinkedCatalogSession,Folder.LinkedCatalogSession)))
            throw LinkSession.Unavailable("手机目录已变化，请重新打开。");
        var added = PageWindow.NewRows(Rows,response.List,item => item.BrowseKey);
        Rows.AddRange(added);
        Next = added.Count > 0 && page < response.PageCount && page < 100000 ? page + 1 : 0;
        return added;
    }
}
