import XCTest

/// `-DysonFakeMode` flows (scripted pairing server, fake hub): LAYOUT ids are accessibility identifiers.
final class HostsFlowTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    @MainActor
    private func launch(_ args: [String] = []) -> XCUIApplication {
        let app = XCUIApplication()
        app.launchArguments = ["-DysonFakeMode"] + args
        app.launch()
        return app
    }

    @MainActor
    private func el(_ app: XCUIApplication, _ id: String) -> XCUIElement { app.descendants(matching: .any)[id].firstMatch }

    @MainActor
    private func assertOrder(_ app: XCUIApplication, _ ids: [String], file: StaticString = #filePath, line: UInt = #line) {
        var last = -CGFloat.infinity
        for id in ids {
            let e = el(app, id)
            XCTAssertTrue(e.waitForExistence(timeout: 10), "\(id) missing", file: file, line: line)
            XCTAssertGreaterThanOrEqual(e.frame.minY, last, "\(id) out of LAYOUT order", file: file, line: line)
            last = e.frame.minY
        }
    }

    @MainActor
    func testHostsRegionsInOrder() {
        let app = launch()
        XCTAssertTrue(el(app, "S1").waitForExistence(timeout: 10))
        assertOrder(app, ["S1.a.enter", "S1.b", "S1.b.row", "S1.c", "S1.c.row"])
        XCTAssertTrue(app.staticTexts["Incompatible"].exists)
    }

    @MainActor
    func testPairDiscoveredHostThenConnected() {
        let app = launch()
        let studio = app.buttons.matching(identifier: "S1.c.row").element(boundBy: 0)
        XCTAssertTrue(studio.waitForExistence(timeout: 10))
        studio.tap()
        assertOrder(app, ["S3.a", "S3.a.name", "S3.a.request"])
        el(app, "S3.a.request").tap()
        let code = el(app, "S3.b.code")
        XCTAssertTrue(code.waitForExistence(timeout: 10))
        assertOrder(app, ["S3.b.code", "S3.b.elapsed", "S3.b.cancel"])
        XCTAssertTrue(el(app, "S4").waitForExistence(timeout: 15))
        XCTAssertTrue(el(app, "S4.c.row").waitForExistence(timeout: 10))
    }

    @MainActor
    func testPairingDenied() {
        let app = launch(["-DysonFakePairing", "denied", "-DysonFakeStart", "pairing"])
        el(app, "S3.a.request").tap()
        XCTAssertTrue(el(app, "S3.c").waitForExistence(timeout: 15))
        assertOrder(app, ["S3.c", "S3.c.primary", "S3.c.secondary"])
        el(app, "S3.c.secondary").tap()
        XCTAssertTrue(el(app, "S1").waitForExistence(timeout: 10))
    }

    @MainActor
    func testRevokedOpensS8a() {
        let app = launch(["-DysonFakeBlocked", "revoked"])
        XCTAssertTrue(el(app, "S8.a").waitForExistence(timeout: 10))
        assertOrder(app, ["S8.a.primary", "S8.a.secondary"])
        el(app, "S8.a.secondary").tap()
        XCTAssertTrue(el(app, "S1").waitForExistence(timeout: 10))
    }

    @MainActor
    func testIdentityChangedOpensS8bWithConfirm() {
        let app = launch(["-DysonFakeBlocked", "identity"])
        XCTAssertTrue(el(app, "S8.b").waitForExistence(timeout: 10))
        assertOrder(app, ["S8.b.primary", "S8.b.secondary"])
        el(app, "S8.b.primary").tap()
        XCTAssertTrue(el(app, "S8.b.confirm").waitForExistence(timeout: 5))
    }

    @MainActor
    func testManualEntryRegions() {
        let app = launch(["-DysonFakeStart", "manual"])
        assertOrder(app, ["S2.a.host", "S2.a.port", "S2.a.connect"])
        el(app, "S2.a.host").tap()
        el(app, "S2.a.host").typeText("192.168.1.40")
        el(app, "S2.a.connect").tap()
        XCTAssertTrue(el(app, "S2.b").waitForExistence(timeout: 10))
        assertOrder(app, ["S2.b.fingerprint", "S2.b.matches", "S2.b.nomatch"])
        el(app, "S2.b.matches").tap()
        XCTAssertTrue(el(app, "S3.a").waitForExistence(timeout: 10))
    }

    @MainActor
    func testAboutSheet() {
        let app = launch()
        el(app, "S1.a.overflow").tap()
        el(app, "S1.a.about").tap()
        XCTAssertTrue(el(app, "S9").waitForExistence(timeout: 10))
        assertOrder(app, ["S9.version", "S9.licenses"])
        el(app, "S9.close").tap()
        XCTAssertTrue(el(app, "S1").waitForExistence(timeout: 10))
    }
}
