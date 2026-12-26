import XCTest

/// S6 / S7 against the fake hub (`-DysonFakeMode`): the Meta root `meta-w1` and the busy classic session `s-fix-ci`.
final class ConversationFlowTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    @MainActor
    private func launch(_ args: [String]) -> XCUIApplication {
        let app = XCUIApplication()
        app.launchArguments = ["-DysonFakeMode"] + args
        app.launch()
        return app
    }

    @MainActor
    private func el(_ app: XCUIApplication, _ id: String) -> XCUIElement { app.descendants(matching: .any)[id].firstMatch }

    @MainActor
    private func meta() -> XCUIApplication {
        let app = launch(["-DysonFakeStart", "meta"])
        XCTAssertTrue(el(app, "S6.d3a").waitForExistence(timeout: 15), "Meta transcript not shown")
        return app
    }

    @MainActor
    func testRegionsInOrder() {
        let app = meta()
        // midY: the feed scrolls under the translucent top bar, so its frame starts at 0.
        var last = -CGFloat.infinity
        for id in ["S6.a", "S6.d", "S6.f"] {
            let e = el(app, id)
            XCTAssertTrue(e.waitForExistence(timeout: 10), "\(id) missing")
            XCTAssertGreaterThan(e.frame.midY, last, "\(id) out of LAYOUT order")
            last = e.frame.midY
        }
        XCTAssertTrue(el(app, "S6").exists)
        XCTAssertTrue(el(app, "S6.a.menu").exists)
    }

    @MainActor
    func testMetaTranscript() {
        let app = meta()
        // The feed opens at its end: the newest rows first, then scroll up for the older ones (the stack is lazy).
        // C34c: the question card is an A2UI surface (S6.k), never the native S7 card.
        XCTAssertTrue(el(app, "a2ui:ChoicePicker").waitForExistence(timeout: 5), "question card missing")
        XCTAssertFalse(el(app, "S7").exists)
        XCTAssertTrue(el(app, "S6.d2a").exists, "image chip missing")
        let feed = el(app, "S6.d")
        let comment = app.staticTexts["Please keep it short"]
        for _ in 0..<4 where !comment.exists { feed.swipeDown() }
        XCTAssertTrue(comment.waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["Opened plan 446 for you."].exists)
        XCTAssertFalse(app.staticTexts["[spoken] Opened plan 446."].exists)
    }

    /// A tall A2UI surface as the newest turn must not leave the feed blank (the initial bottom offset overshot the content).
    @MainActor
    func testDashboardSurfaceShownAtEnd() {
        let app = launch(["-DysonFakeStart", "meta", "-DysonFakeDashboard"])
        XCTAssertTrue(el(app, "a2ui:PipelineRun").waitForExistence(timeout: 15), "dashboard surface not shown")
        XCTAssertTrue(el(app, "a2ui:BarChart").exists)
    }

    @MainActor
    func testSendShowsPendingThenTurn() {
        let app = meta()
        let field = el(app, "S6.f.field")
        field.tap()
        field.typeText("Hello there")
        el(app, "S6.f.send").tap()
        XCTAssertTrue(app.staticTexts["Hello there"].waitForExistence(timeout: 5))
        XCTAssertTrue(el(app, "S6.c").waitForExistence(timeout: 5), "busy strip missing")
        XCTAssertTrue(app.staticTexts["Done: Hello there"].waitForExistence(timeout: 15))
        XCTAssertFalse(el(app, "S6.d5").exists)
    }

    @MainActor
    func testAnswerQuestion() {
        let app = meta()
        let master = app.buttons["master"]
        XCTAssertTrue(master.waitForExistence(timeout: 5))
        master.tap()
        // The derived card's Submit, by label: the deploy form's Deploy shares the a2ui:Button.btn id and query order is not feed order.
        let submit = app.buttons.matching(NSPredicate(format: "identifier == 'a2ui:Button.btn' AND label == 'Submit answer'")).firstMatch
        XCTAssertTrue(submit.waitForExistence(timeout: 5))
        submit.tap()
        // Answered: the derived card is rebuilt without its Submit.
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: submit)
        wait(for: [gone], timeout: 10)
    }

    @MainActor
    func testModelSheetApply() {
        let app = meta()
        let button = el(app, "S6.f.model")
        XCTAssertTrue(button.waitForExistence(timeout: 10))
        XCTAssertTrue(button.label.hasPrefix("claude-sonnet-5-5"), button.label)
        button.tap()
        XCTAssertTrue(el(app, "S6.h").waitForExistence(timeout: 5))
        app.buttons.matching(identifier: "S6.h.model").element(boundBy: 0).tap()
        el(app, "S6.h.apply").tap()
        let predicate = NSPredicate(format: "label BEGINSWITH 'claude-opus-5-5'")
        expectation(for: predicate, evaluatedWith: el(app, "S6.f.model"))
        waitForExpectations(timeout: 10)
    }

    @MainActor
    func testBusySessionQueueThenStop() {
        let app = launch(["-DysonFakeStart", "sessions"])
        let row = app.staticTexts["Fix flaky CI test"]
        XCTAssertTrue(row.waitForExistence(timeout: 15))
        row.tap()
        XCTAssertTrue(el(app, "S6.f.stop").waitForExistence(timeout: 15), "Stop missing while busy")
        let field = el(app, "S6.f.field")
        field.tap()
        field.typeText("One more")
        el(app, "S6.f.send").tap()
        XCTAssertTrue(app.staticTexts["Queued"].waitForExistence(timeout: 5))
        XCTAssertTrue(el(app, "S6.f.stop").waitForExistence(timeout: 5))
        el(app, "S6.f.stop").tap()
        // Stop ends only the running turn: the queued prompts (two canned, then ours) still run, about 6 s each, then idle.
        XCTAssertTrue(el(app, "S6.f.stop").exists, "still busy with the queue")
        XCTAssertTrue(app.staticTexts["Done: One more"].waitForExistence(timeout: 40), "queued prompt did not run")
        XCTAssertTrue(el(app, "S6.f.send").waitForExistence(timeout: 10))
        let gone = expectation(for: NSPredicate(format: "exists == false"), evaluatedWith: el(app, "S6.c"))
        wait(for: [gone], timeout: 10)
    }
}
