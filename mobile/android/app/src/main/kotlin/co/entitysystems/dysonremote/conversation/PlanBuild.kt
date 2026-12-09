package co.entitysystems.dysonremote.conversation

/** F55 Build button state of the open plan sheet. Requested = the message went out; it settles when the plan turns Building. */
enum class PlanBuild { Idle, Sending, Requested, Failed }

/**
 * Port of DysonMetaPlanDisplayPath.FormatBuildPrompt: the chat message that asks the Meta Agent to call BeginBuildPlan (the desktop Build
 * button sends the same text). The fixture mobile/contract-fixtures/v1/plan-build-message.json is the drift judge (PlanBuildTest).
 */
internal fun planBuildMessage(planId: Long, title: String?): String {
    val name = title?.trim().takeUnless { it.isNullOrEmpty() } ?: "Untitled"
    return "Begin build of plan `$planId` ($name). Call BeginBuildPlan with that planId."
}

/** Port of DysonMetaPlanDisplayPath.CanBuild: any status but Building, and the Meta root can take a message. */
internal fun canBuildPlan(status: String?, sessionReady: Boolean): Boolean = status != "Building" && sessionReady

/** The open plan's status: the live list (PlansChanged pushes) wins over the GetPlan snapshot. */
internal fun MetaPanelUiState.planSheetStatus(): String? {
    val sheet = planSheet ?: return null
    return (plans as? Loadable.Ready)?.value?.firstOrNull { it.id == sheet.planId }?.status ?: sheet.status
}

/**
 * F54: the floating Build button shows once the body is loaded and the comment editor is closed, under the desktop rule
 * ([canBuildPlan]: not Building, a send path and a live connection). A request in flight or sent keeps it shown (disabled).
 */
internal fun MetaPanelUiState.planBuildShown(): Boolean {
    val sheet = planSheet ?: return false
    if (sheet.body !is Loadable.Ready || sheet.comments.editor != null) return false
    if (sheet.build == PlanBuild.Sending || sheet.build == PlanBuild.Requested) return true
    return canBuildPlan(planSheetStatus(), commentsEnabled && connected)
}

/** A sent request is done once the plan is Building: the button then hides by the rule instead of staying "requested". */
internal fun MetaPanelUiState.settleBuild(): MetaPanelUiState {
    val sheet = planSheet ?: return this
    return if (sheet.build == PlanBuild.Requested && planSheetStatus() == "Building") copy(planSheet = sheet.copy(build = PlanBuild.Idle)) else this
}
