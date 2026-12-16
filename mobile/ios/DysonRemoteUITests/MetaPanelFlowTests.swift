import XCTest

/// S10 Meta panel, agent logs, the S6.d9 tool log and S6.d8 chat comments against the fake hub (`-DysonFakeMode`, Meta root `meta-w1`).
final class MetaPanelFlowTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    @MainActor
    private func launch(_ extra: [String] = []) -> XCUIApplication {
        let app = XCUIApplication()
        app.launchArguments = ["-DysonFakeMode", "-DysonFakeStart", "meta"] + extra
        app.launch()
        XCTAssertTrue(el(app, "S6.d3a").waitForExistence(timeout: 15), "Meta transcript not shown")
        return app
    }

    @MainActor
    private func el(_ app: XCUIApplication, _ id: String) -> XCUIElement { app.descendants(matching: .any)[id].firstMatch }

    @MainActor
    private func openPanel(_ app: XCUIApplication) -> XCUIElement {
        let toggle = el(app, "S6.g")
        XCTAssertTrue(toggle.waitForExistence(timeout: 10), "S6.g missing")
        XCTAssertEqual(toggle.value as? String, "Closed")
        toggle.tap()
        let panel = el(app, "S10")
        XCTAssertTrue(panel.waitForExistence(timeout: 5), "S10 missing")
        return panel
    }

    @MainActor
    private func selectTab(_ app: XCUIApplication, _ index: Int) {
        let tabs = el(app, "S10.b").segmentedControls.firstMatch
        XCTAssertTrue(tabs.waitForExistence(timeout: 5))
        tabs.buttons.element(boundBy: index).tap()
    }

    @MainActor
    func testPanelRegionsInOrderAndClose() {
        let app = launch()
        _ = openPanel(app)
        var last = -CGFloat.infinity
        for id in ["S10.a", "S10.b", "S10.c"] {
            let e = el(app, id)
            XCTAssertTrue(e.waitForExistence(timeout: 10), "\(id) missing")
            XCTAssertGreaterThan(e.frame.midY, last, "\(id) out of LAYOUT order")
            last = e.frame.midY
        }
        XCTAssertTrue(el(app, "S10.c1").waitForExistence(timeout: 5), "agent card missing")
        XCTAssertTrue(el(app, "S10.c2").exists, "nested rows missing")
        // Counts show once loaded.
        XCTAssertTrue(el(app, "S10.b").segmentedControls.buttons["Agents (2)"].waitForExistence(timeout: 5))
        el(app, "S10.a.close").tap()
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: el(app, "S10"))
        wait(for: [gone], timeout: 5)
    }

    @MainActor
    func testPlansTabOpensSheetWithIdPill() {
        let app = launch()
        _ = openPanel(app)
        selectTab(app, 1)
        let row = el(app, "S10.d.row")
        XCTAssertTrue(row.waitForExistence(timeout: 5), "plan row missing")
        XCTAssertTrue(el(app, "S10.d.archived").exists, "archived section missing")
        XCTAssertTrue(el(app, "S10.plan.id").exists, "#id pill missing")
        row.tap()
        XCTAssertTrue(el(app, "S10.f").waitForExistence(timeout: 5), "plan sheet missing")
        XCTAssertTrue(el(app, "S10.f.body").waitForExistence(timeout: 5), "plan body missing")
        XCTAssertTrue(el(app, "S10.f").descendants(matching: .any)["S10.plan.id"].exists, "sheet #id pill missing")
        XCTAssertTrue(el(app, "S10.f.comment").exists, "Comment header button missing")
    }

    @MainActor
    func testAnswerFromQuestionsTab() {
        let app = launch()
        let panel = openPanel(app)
        selectTab(app, 2)
        let row = el(app, "S10.g.row")
        XCTAssertTrue(row.waitForExistence(timeout: 5), "question row missing")
        row.tap()
        let master = panel.buttons["master"]
        XCTAssertTrue(master.waitForExistence(timeout: 5))
        master.tap()
        panel.buttons["S7.e"].tap()
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: row)
        wait(for: [gone], timeout: 10)
    }

    /// Answering with the custom field focused (keyboard up): the row goes and the app still responds.
    @MainActor
    func testAnswerWithCustomTextKeepsAppResponsive() {
        let app = launch()
        let panel = openPanel(app)
        selectTab(app, 2)
        let row = el(app, "S10.g.row")
        XCTAssertTrue(row.waitForExistence(timeout: 5), "question row missing")
        row.tap()
        let field = el(app, "S7.d")
        XCTAssertTrue(field.waitForExistence(timeout: 5))
        field.tap()
        field.typeText("staging please")
        let submit = panel.buttons["S7.e"]
        let hittable = expectation(for: NSPredicate(format: "hittable == true"), evaluatedWith: submit)
        wait(for: [hittable], timeout: 5)
        submit.tap()
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: row)
        wait(for: [gone], timeout: 10)
        el(app, "S10.a.close").tap()
        let closed = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: el(app, "S10"))
        wait(for: [closed], timeout: 5)
    }

    @MainActor
    func testShowInChatClosesPanel() {
        let app = launch()
        _ = openPanel(app)
        selectTab(app, 2)
        let row = el(app, "S10.g.row")
        XCTAssertTrue(row.waitForExistence(timeout: 5))
        row.tap()
        let chat = el(app, "S10.g.chat")
        XCTAssertTrue(chat.waitForExistence(timeout: 5))
        chat.tap()
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: el(app, "S10"))
        wait(for: [gone], timeout: 5)
        XCTAssertTrue(el(app, "a2ui:ChoicePicker").waitForExistence(timeout: 5), "question not in view")
    }

    @MainActor
    func testAgentLogIsReadOnlyAndToolRowsExpand() {
        let app = launch()
        _ = openPanel(app)
        let card = el(app, "S10.c1")
        XCTAssertTrue(card.waitForExistence(timeout: 5))
        card.tap()
        XCTAssertTrue(app.navigationBars.staticTexts["Add the Meta panel"].waitForExistence(timeout: 10) || el(app, "S6.a").exists)
        let call = el(app, "S6.d9a")
        XCTAssertTrue(call.waitForExistence(timeout: 15), "tool row missing")
        XCTAssertFalse(el(app, "S6.f").exists, "agent log must not offer the composer")
        XCTAssertFalse(el(app, "S6.g").exists, "agent log has no panel")
        // The newest turn's log is always open (no S6.d9h header); its round-0 interim text shows above the calls.
        XCTAssertTrue(el(app, "S6.d9i").exists, "interim text missing")
        call.tap()
        XCTAssertTrue(el(app, "S6.d9b").waitForExistence(timeout: 5), "tool detail missing")
        // Back to the Meta root keeps the connection.
        app.navigationBars.buttons.element(boundBy: 0).tap()
        XCTAssertTrue(el(app, "S6.g").waitForExistence(timeout: 10))
        XCTAssertTrue(el(app, "S6.f").exists)
    }

    @MainActor
    func testCommentOnBubbleThenSend() {
        let app = launch()
        let feed = el(app, "S6.d")
        let bubble = app.staticTexts["Please keep it short"]
        for _ in 0..<4 where !bubble.exists { feed.swipeDown() }
        XCTAssertTrue(bubble.waitForExistence(timeout: 5))
        bubble.press(forDuration: 1.2)
        let comment = app.menuItems["Comment"].exists ? app.menuItems["Comment"] : app.buttons["Comment"]
        XCTAssertTrue(comment.waitForExistence(timeout: 5), "Comment edit-menu action missing")
        comment.tap()
        let field = el(app, "S10.f2.field")
        XCTAssertTrue(field.waitForExistence(timeout: 5), "comment editor missing")
        XCTAssertTrue(el(app, "S10.f2.quote").exists)
        field.typeText("Shorter please")
        el(app, "S10.f2.add").tap()
        let pill = el(app, "S6.i")
        XCTAssertTrue(pill.waitForExistence(timeout: 5), "comments pill missing")
        pill.tap()
        XCTAssertTrue(el(app, "S6.j").waitForExistence(timeout: 5), "pending card missing")
        XCTAssertTrue(el(app, "S10.f3.row").exists)
        el(app, "S6.j.send").tap()
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: pill)
        wait(for: [gone], timeout: 10)
    }
}
