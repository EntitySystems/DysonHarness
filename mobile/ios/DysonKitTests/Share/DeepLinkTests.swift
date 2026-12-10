import Foundation
import Testing
@testable import DysonKit

struct DeepLinkTests {
    @Test func parsesHostWorkDirAndSession() throws {
        let url = try #require(URL(string: "dysonremote://open?host=h1&wd=w1&session=s1"))
        #expect(DeepLink.parse(url) == .opened(hostId: "h1", workDirId: "w1", sessionId: "s1"))
    }

    @Test func hostOnlyAndEmptyValuesAreNil() throws {
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open?host=h1"))) == .opened(hostId: "h1", workDirId: nil, sessionId: nil))
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open?host=h1&wd=&session="))) == .opened(hostId: "h1", workDirId: nil, sessionId: nil))
    }

    @Test func rejectsOtherSchemesHostsAndMissingHost() throws {
        #expect(DeepLink.parse(try #require(URL(string: "https://open?host=h1"))) == nil)
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://pair?host=h1"))) == nil)
        #expect(DeepLink.parse(try #require(URL(string: "dysonremote://open?wd=w1"))) == nil)
        #expect(DeepLink.parse(DeepLink.appURL) == nil)
    }

    @Test func buildRoundTripsAwkwardIds() throws {
        let url = try #require(DeepLink.url(hostId: "a&b=c+d e", workDirId: "w/1", sessionId: nil))
        #expect(url.scheme == "dysonremote" && url.host() == "open")
        #expect(DeepLink.parse(url) == .opened(hostId: "a&b=c+d e", workDirId: "w/1", sessionId: nil))
    }
}
