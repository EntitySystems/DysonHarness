import Foundation
import Testing
@testable import DysonKit

struct ConversationTitleTests {
    @Test func metaRoot() {
        #expect(conversationTitle(isMetaRoot: true, title: "x", workDirName: "DysonHarness", metaTitle: { "Meta - \($0)" }, metaShort: "Meta") == "Meta - DysonHarness")
        #expect(conversationTitle(isMetaRoot: true, title: nil, workDirName: "  ", metaTitle: { "Meta - \($0)" }, metaShort: "Meta") == "Meta")
        #expect(conversationTitle(isMetaRoot: true, title: nil, workDirName: nil, metaTitle: { "Meta - \($0)" }, metaShort: "Meta") == "Meta")
    }

    @Test func classicFallsBackToAgentMode() {
        #expect(conversationTitle(isMetaRoot: false, title: "Fix CI", agentMode: "Work", workDirName: "d") == "Fix CI")
        #expect(conversationTitle(isMetaRoot: false, title: "  ", agentMode: "Plan", workDirName: "d") == "Plan")
        #expect(conversationTitle(isMetaRoot: false, title: nil, agentMode: "Plan", workDirName: nil) == "Plan")
    }

    @Test func sharedStringsFormat() {
        #expect(L("conv_meta_title", "Site") == "Meta - Site")
        #expect(L("conv_meta_title_short") == "Meta")
    }
}
