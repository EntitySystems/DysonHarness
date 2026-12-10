import Foundation
import Testing
@testable import DysonKit

struct DeepLinkTests {
    @Test func parsesHostWorkDirAndSession() throws {
        let url = try #require(URL(string: "dysonremote://open?host=h1&wd=w1&session=s1"))
        #expect(DeepLink.parse(url) == .opened(hostId: "h1", workDirId: "w1", sessionId: "s1"))
    }

    @Test func metaFlagMarksAMetaRoot() throws {
        let url = try #require(URL(string: "dysonremote://open?host=h1&wd=w1&session=meta-w1&meta=1"))
        #expect(DeepLink.parse(url) == .opened(hostId: "h1", workDirId: "w1", sessionId: "meta-w1", isMetaRoot: true))
    }

    @Test func hostOnlyAndEmptyValuesAreNil() throws {
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open?host=h1"))) == .opened(hostId: "h1", workDirId: nil, sessionId: nil))
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open?host=h1&wd=&session="))) == .opened(hostId: "h1", workDirId: nil, sessionId: nil))
    }

    @Test func rejectsOtherSchemesHostsAndMissingHost() throws {
        #expect(DeepLink.parse(try #require(URL(string: "https://open?host=h1"))) == nil)
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://pair?host=h1"))) == nil)
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open?wd=w1"))) == nil)
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open"))) == nil)
    }

    @Test func decodesPercentEncodedIds() throws {
        let url = try #require(URL(string: "dysonremote://open?host=a%26b%3Dc%2Bd%20e&wd=w%2F1"))
        #expect(DeepLink.parse(url) == .opened(hostId: "a&b=c+d e", workDirId: "w/1", sessionId: nil))
    }

    @Test func targetStackOpensMetaRootsAsTheStackRoot() {
        let dir = WorkDirectoryDto(id: "w1", name: "DysonHarness", path: "", lastOpenedUtc: nil)
        let meta = AppRootView.targetStack(current: [], hostId: "h", workDirId: "w1", sessionId: "meta-w1", isMetaRoot: true, knownDir: dir)
        #expect(meta == NavStack.metaRootStack(hostId: "h", workDir: dir, sessionId: "meta-w1"))
        let classic = AppRootView.targetStack(current: [], hostId: "h", workDirId: "w1", sessionId: "s1", isMetaRoot: false)
        #expect(classic.count == 2 && classic.first == .workDirs(hostId: "h"))
        #expect(AppRootView.targetStack(current: meta, hostId: "h", workDirId: nil, sessionId: nil, isMetaRoot: false) == [.workDirs(hostId: "h")])
        // The conversation already on top stays as it is (no reload).
        #expect(AppRootView.targetStack(current: meta, hostId: "h", workDirId: "w1", sessionId: "meta-w1", isMetaRoot: true) == meta)
    }

    @Test func notificationUserInfoCarriesTheMetaRootFlag() {
        let meta: [AnyHashable: Any] = ["hostId": "h1", "workDirId": "w1", "sessionId": "meta-w1", "metaRoot": "1"]
        #expect(NotificationRouter.openedEvent(meta) == .opened(hostId: "h1", workDirId: "w1", sessionId: "meta-w1", isMetaRoot: true))
        let classic: [AnyHashable: Any] = ["hostId": "h1", "workDirId": "w1", "sessionId": "s1"]
        #expect(NotificationRouter.openedEvent(classic) == .opened(hostId: "h1", workDirId: "w1", sessionId: "s1"))
        #expect(NotificationRouter.openedEvent(["sessionId": "s1"]) == nil)
    }
}
