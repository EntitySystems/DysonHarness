import SwiftUI

/// Draws one component's own content; the host frame adds the `a2ui:<Component>` identifier, `@accessibility`, the entrance fade and
/// the unknown card. Must not crash on a missing or mistyped prop: draw nothing or the default instead.
typealias A2uiRenderer = @MainActor (A2uiNode) -> AnyView

/// Component name -> renderer. Each group map lives in its own file (`Renderers/Layout.swift`, ...), so slices stay disjoint. A name
/// without an entry renders the S6.k1 "Shown on desktop" card. Guard: `A2uiCatalogTests`.
enum A2uiRegistry {
    static let renderers: [String: A2uiRenderer] = [layoutRenderers, textRenderers, inputRenderers, overlayRenderers]
        .reduce(into: [:]) { all, group in all.merge(group) { first, _ in first } }

    /// The Data, Charts, Media and Dyson names (42) that Part 6 (plan 478) renders; it empties this set.
    static let pendingPart6: Set<String> = [
        // Data
        "Agenda", "Avatar", "AvatarGroup", "ComparisonTable", "DataTable", "KeyValueList", "ListItem", "Map", "Progress", "RadialProgress",
        "Rating", "Stat", "StatGroup", "Table", "TableCell", "TableRow", "TableSection", "TagList", "Timeline",
        // Charts
        "AreaChart", "BarChart", "Chart", "Gauge", "LineChart", "PieChart", "Sparkline",
        // Media
        "AudioPlayer", "Citation", "EntityCard", "Favicon", "Icon", "Image", "LinkCard", "Video",
        // Dyson
        "ActionButton", "DirectoryView", "LocalVideo", "Model3D", "PipelineRun", "QuestionSlot", "SubagentTasks", "TreeDiagram",
    ]
}
