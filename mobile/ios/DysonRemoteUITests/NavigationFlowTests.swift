import XCTest

/// `-DysonFakeMode` navigation (fake hub: work directories w1-w3, sessions `meta-<dir>`, `s-fix-ci`, `s-plan`): S4 -> Meta root
/// S6 -> S11 drawer -> S5 -> classic S6 -> S1. LAYOUT ids are accessibility identifiers.
final class NavigationFlowTests: XCTestCase {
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
    private func openDrawer(_ app: XCUIApplication) {
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        let menu = el(app, "S6.a.menu")
        XCTAssertTrue(menu.waitForExistence(timeout: 10), "S6.a.menu missing (ConversationView renders it from onMenu)")
        menu.tap()
        XCTAssertTrue(el(app, "S11").waitForExistence(timeout: 5))
    }

    // MARK: S4 / S5 (independent of the S6 body)

    @MainActor
    func testWorkDirsRegionsInOrder() {
        let app = launch(["-DysonFakeStart", "workdirs"])
        XCTAssertTrue(el(app, "S4").waitForExistence(timeout: 10))
        // The List's frame runs under the translucent bar (minY 0): order is checked by its rows.
        XCTAssertTrue(el(app, "S4.c").waitForExistence(timeout: 10))
        assertOrder(app, ["S4.a", "S4.c.row"])
        XCTAssertTrue(el(app, "S4.a.switch").exists)
        XCTAssertEqual(app.buttons.matching(identifier: "S4.c.row").count, 3)
    }

    @MainActor
    func testWorkDirRowOpensMetaRootWithoutBack() {
        let app = launch(["-DysonFakeStart", "workdirs"])
        let row = app.buttons.matching(identifier: "S4.c.row").element(boundBy: 0)
        XCTAssertTrue(row.waitForExistence(timeout: 10))
        row.tap()
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        XCTAssertFalse(el(app, "S4").exists)
        // The Meta root is the stack root: no Back button.
        XCTAssertFalse(app.navigationBars.buttons["Back"].exists)
    }

    @MainActor
    func testSwitchHostFromWorkDirsGoesToHosts() {
        let app = launch(["-DysonFakeStart", "workdirs"])
        XCTAssertTrue(el(app, "S4.a.switch").waitForExistence(timeout: 10))
        el(app, "S4.a.switch").tap()
        XCTAssertTrue(el(app, "S1").waitForExistence(timeout: 10))
    }

    @MainActor
    func testSessionsRegionsInOrderAndClassicRowPushes() {
        let app = launch(["-DysonFakeStart", "sessions"])
        XCTAssertTrue(el(app, "S5").waitForExistence(timeout: 10))
        assertOrder(app, ["S5.c", "S5.row", "S5.d"])
        XCTAssertEqual(app.buttons.matching(identifier: "S5.row").count, 3)
        XCTAssertTrue(app.staticTexts["2 queued"].exists)
        // The last row is a classic session: pushed on top of S5, with Back.
        app.buttons.matching(identifier: "S5.row").element(boundBy: 2).tap()
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        let back = app.navigationBars.buttons.element(boundBy: 0)
        XCTAssertTrue(back.waitForExistence(timeout: 5))
        back.tap()
        XCTAssertTrue(el(app, "S5").waitForExistence(timeout: 10))
    }

    @MainActor
    func testSessionsMetaRowResetsToMetaRoot() {
        let app = launch(["-DysonFakeStart", "sessions"])
        let meta = app.buttons.matching(identifier: "S5.row").element(boundBy: 0)
        XCTAssertTrue(meta.waitForExistence(timeout: 10))
        meta.tap()
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        XCTAssertFalse(el(app, "S5").exists)
    }

    // MARK: S11 drawer (needs S6.a.menu from ConversationView)

    @MainActor
    func testDrawerRegionsInOrder() {
        let app = launch(["-DysonFakeStart", "meta"])
        openDrawer(app)
        assertOrder(app, ["S11.a", "S11.b", "S11.b.row", "S11.c", "S11.d"])
        XCTAssertTrue(el(app, "S11.b.current").exists)
        XCTAssertTrue(el(app, "S11.scrim").exists)
    }

    @MainActor
    func testDrawerScrimCloses() {
        let app = launch(["-DysonFakeStart", "meta"])
        openDrawer(app)
        // The panel covers the scrim's start side: tap near the trailing edge.
        el(app, "S11.scrim").coordinate(withNormalizedOffset: CGVector(dx: 0.97, dy: 0.5)).tap()
        XCTAssertTrue(el(app, "S11").waitForNonExistence(timeout: 5))
        XCTAssertTrue(el(app, "S6").exists)
    }

    @MainActor
    func testDrawerSwitchesWorkDirectory() {
        let app = launch(["-DysonFakeStart", "meta"])
        openDrawer(app)
        // w1 is current; pick the second directory.
        let other = app.buttons.matching(identifier: "S11.b.row").element(boundBy: 1)
        XCTAssertTrue(other.waitForExistence(timeout: 10))
        other.tap()
        XCTAssertTrue(el(app, "S11").waitForNonExistence(timeout: 10))
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
    }

    @MainActor
    func testDrawerAllSessionsThenClassicSession() {
        let app = launch(["-DysonFakeStart", "meta"])
        openDrawer(app)
        el(app, "S11.c").tap()
        XCTAssertTrue(el(app, "S5").waitForExistence(timeout: 10))
        assertOrder(app, ["S5.c", "S5.d"])
        app.buttons.matching(identifier: "S5.row").element(boundBy: 1).tap()
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        XCTAssertTrue(app.navigationBars.buttons.element(boundBy: 0).exists) // Back to S5
    }

    // MARK: F54 edge drag, F60 settings cog

    @MainActor
    private func edgeDrag(_ app: XCUIApplication, fromX x: CGFloat) {
        let start = app.coordinate(withNormalizedOffset: CGVector(dx: 0, dy: 0.5)).withOffset(CGVector(dx: x, dy: 0))
        start.press(forDuration: 0.05, thenDragTo: start.withOffset(CGVector(dx: 180, dy: 0)))
    }

    @MainActor
    func testEdgeDragOpensDrawerOnMetaRoot() {
        let app = launch(["-DysonFakeStart", "meta"])
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        edgeDrag(app, fromX: 10)
        XCTAssertTrue(el(app, "S11").waitForExistence(timeout: 5))
        XCTAssertEqual(el(app, "S11.scrim").label, "Close navigation menu")
    }

    @MainActor
    func testEdgeDragOutsideBandDoesNotOpenDrawer() {
        let app = launch(["-DysonFakeStart", "meta"])
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        edgeDrag(app, fromX: 120)
        XCTAssertFalse(el(app, "S11").waitForExistence(timeout: 2))
    }

    @MainActor
    func testClassicConversationKeepsBackSwipe() {
        let app = launch(["-DysonFakeStart", "sessions"])
        let classic = app.buttons.matching(identifier: "S5.row").element(boundBy: 2)
        XCTAssertTrue(classic.waitForExistence(timeout: 10))
        classic.tap()
        XCTAssertTrue(el(app, "S6").waitForExistence(timeout: 10))
        // The F54 band is not attached here: a drag in it never opens the drawer, and Back still returns to S5.
        edgeDrag(app, fromX: 10)
        XCTAssertFalse(el(app, "S11").waitForExistence(timeout: 2))
        // The system back swipe may already have popped to S5; otherwise tap Back.
        if el(app, "S6").exists { app.navigationBars.buttons.element(boundBy: 0).tap() }
        XCTAssertTrue(el(app, "S5").waitForExistence(timeout: 10))
    }

    @MainActor
    func testDrawerCogOpensSettingsSheet() {
        let app = launch(["-DysonFakeStart", "meta"])
        openDrawer(app)
        let cog = el(app, "S11.a.settings")
        XCTAssertTrue(cog.waitForExistence(timeout: 5))
        XCTAssertEqual(cog.label, "Settings")
        cog.tap()
        XCTAssertTrue(el(app, "S12").waitForExistence(timeout: 5))
        XCTAssertFalse(el(app, "S11").exists)
        assertOrder(app, ["S12.a", "S12.c", "S12.c1", "S12.c2"])
        el(app, "S12.a.close").tap()
        XCTAssertTrue(el(app, "S12").waitForNonExistence(timeout: 5))
        XCTAssertTrue(el(app, "S6").exists)
    }

    @MainActor
    func testHostsOverflowOpensSettingsSheet() {
        let app = launch()
        let overflow = el(app, "S1.a.overflow")
        XCTAssertTrue(overflow.waitForExistence(timeout: 10))
        overflow.tap()
        el(app, "S1.a.settings").tap()
        XCTAssertTrue(el(app, "S12").waitForExistence(timeout: 5))
        XCTAssertTrue(el(app, "S12.c2").exists)
    }

    @MainActor
    func testDrawerSwitchDesktopGoesToHosts() {
        let app = launch(["-DysonFakeStart", "meta"])
        openDrawer(app)
        el(app, "S11.d").tap()
        XCTAssertTrue(el(app, "S1").waitForExistence(timeout: 10))
    }
}
