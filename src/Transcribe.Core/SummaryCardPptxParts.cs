namespace Transcribe.Core;

/// <summary>
/// The fixed OOXML parts of the card's PowerPoint package: the content types,
/// the package/relationships and a minimal slide master, layout and theme.
/// PowerPoint needs the master/layout/theme skeleton to open a presentation;
/// the card's slide lives on top of it.
/// </summary>
internal static class SummaryCardPptxParts
{
    /// <summary>The package relationships namespace (no trailing slash - unlike the relationship type prefix).</summary>
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Rel = RelNs + "/";
    private const string Pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string Head = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";
    private const string Ns = "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"" + RelNs + "\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"";

    public const string ContentTypes = Head +
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
        "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
        "<Override PartName=\"/ppt/presentation.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml\"/>" +
        "<Override PartName=\"/ppt/slideMasters/slideMaster1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml\"/>" +
        "<Override PartName=\"/ppt/slideLayouts/slideLayout1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml\"/>" +
        "<Override PartName=\"/ppt/theme/theme1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.theme+xml\"/>" +
        "<Override PartName=\"/ppt/slides/slide1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>" +
        "</Types>";

    public const string PackageRels = Head +
        "<Relationships xmlns=\"" + Pkg + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + Rel + "officeDocument\" Target=\"ppt/presentation.xml\"/>" +
        "</Relationships>";

    public const string PresentationXml = Head +
        "<p:presentation " + Ns + ">" +
        "<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>" +
        "<p:sldIdLst><p:sldId id=\"256\" r:id=\"rId2\"/></p:sldIdLst>" +
        "<p:sldSz cx=\"12192000\" cy=\"6858000\"/>" +
        "<p:notesSz cx=\"6858000\" cy=\"9144000\"/>" +
        "</p:presentation>";

    public const string PresentationRels = Head +
        "<Relationships xmlns=\"" + Pkg + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + Rel + "slideMaster\" Target=\"slideMasters/slideMaster1.xml\"/>" +
        "<Relationship Id=\"rId2\" Type=\"" + Rel + "slide\" Target=\"slides/slide1.xml\"/>" +
        "</Relationships>";

    private const string EmptyTree =
        "<p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree>";

    public const string SlideMasterXml = Head +
        "<p:sldMaster " + Ns + ">" +
        "<p:cSld><p:bg><p:bgRef idx=\"1001\"><a:schemeClr val=\"bg1\"/></p:bgRef></p:bg>" + EmptyTree + "</p:cSld>" +
        "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
        "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>" +
        "<p:txStyles><p:titleStyle/><p:bodyStyle/><p:otherStyle/></p:txStyles>" +
        "</p:sldMaster>";

    public const string SlideMasterRels = Head +
        "<Relationships xmlns=\"" + Pkg + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + Rel + "slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>" +
        "<Relationship Id=\"rId2\" Type=\"" + Rel + "theme\" Target=\"../theme/theme1.xml\"/>" +
        "</Relationships>";

    public const string SlideLayoutXml = Head +
        "<p:sldLayout " + Ns + " type=\"blank\">" +
        "<p:cSld name=\"Blank\">" + EmptyTree + "</p:cSld>" +
        "<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr>" +
        "</p:sldLayout>";

    public const string SlideLayoutRels = Head +
        "<Relationships xmlns=\"" + Pkg + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + Rel + "slideMaster\" Target=\"../slideMasters/slideMaster1.xml\"/>" +
        "</Relationships>";

    public const string SlideRels = Head +
        "<Relationships xmlns=\"" + Pkg + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + Rel + "slideLayout\" Target=\"../slideLayouts/slideLayout1.xml\"/>" +
        "</Relationships>";

    public const string ThemeXml = Head +
        "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"transcribe\">" +
        "<a:themeElements>" +
        "<a:clrScheme name=\"transcribe\">" +
        "<a:dk1><a:srgbClr val=\"1F2430\"/></a:dk1><a:lt1><a:srgbClr val=\"F3F5F9\"/></a:lt1>" +
        "<a:dk2><a:srgbClr val=\"4A5262\"/></a:dk2><a:lt2><a:srgbClr val=\"E9F1FB\"/></a:lt2>" +
        "<a:accent1><a:srgbClr val=\"1D5FA8\"/></a:accent1><a:accent2><a:srgbClr val=\"A8690F\"/></a:accent2>" +
        "<a:accent3><a:srgbClr val=\"B3372F\"/></a:accent3><a:accent4><a:srgbClr val=\"1E7B3C\"/></a:accent4>" +
        "<a:accent5><a:srgbClr val=\"4A5262\"/></a:accent5><a:accent6><a:srgbClr val=\"333846\"/></a:accent6>" +
        "<a:hlink><a:srgbClr val=\"1D5FA8\"/></a:hlink><a:folHlink><a:srgbClr val=\"1E7B3C\"/></a:folHlink>" +
        "</a:clrScheme>" +
        "<a:fontScheme name=\"transcribe\">" +
        "<a:majorFont><a:latin typeface=\"Segoe UI Semibold\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont>" +
        "<a:minorFont><a:latin typeface=\"Segoe UI\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont>" +
        "</a:fontScheme>" +
        "<a:fmtScheme name=\"transcribe\">" +
        "<a:fillStyleLst>" + SchemeFill + SchemeFill + SchemeFill + "</a:fillStyleLst>" +
        "<a:lnStyleLst>" + SchemeLine + SchemeLine + SchemeLine + "</a:lnStyleLst>" +
        "<a:effectStyleLst>" + SchemeEffect + SchemeEffect + SchemeEffect + "</a:effectStyleLst>" +
        "<a:bgFillStyleLst>" + SchemeFill + SchemeFill + SchemeFill + "</a:bgFillStyleLst>" +
        "</a:fmtScheme>" +
        "</a:themeElements>" +
        "</a:theme>";

    private const string SchemeFill = "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>";
    private const string SchemeLine = "<a:ln><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln>";
    private const string SchemeEffect = "<a:effectStyle><a:effectLst/></a:effectStyle>";
}
