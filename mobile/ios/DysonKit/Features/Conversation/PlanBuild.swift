import Foundation

/// The chat message that asks the Meta Agent to build a plan (S10 "Build"): the title is trimmed, blank or nil is "Untitled".
nonisolated func formatBuildPrompt(planId: Int, title: String?) -> String {
    let trimmed = title?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
    return "Begin build of plan `\(planId)` (\(trimmed.isEmpty ? "Untitled" : trimmed)). Call BeginBuildPlan with that planId."
}
