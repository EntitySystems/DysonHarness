import Foundation

/// S6.a title (F24). A Meta Agent root reads "Meta - {workDirName}" (`conv_meta_title`), or `conv_meta_title_short` while the name
/// is not known; every other session keeps its title (fallback agentMode). Empty until the session is known.
nonisolated func conversationTitle(
    isMetaRoot: Bool, title: String?, agentMode: String? = nil, workDirName: String?,
    metaTitle: (String) -> String = { L("conv_meta_title", $0) }, metaShort: String = L("conv_meta_title_short")
) -> String {
    if isMetaRoot {
        if let name = workDirName, !name.isBlank { return metaTitle(name) }
        return metaShort
    }
    if let t = title, !t.isBlank { return t }
    return agentMode ?? ""
}
