import XCTest

/// S6.d10 message actions and the S13 sheets against the fake hub (`-DysonFakeMode`): the Meta root's "mt-x" turn holds one
/// action of each route kind plus a PC-only one.
final class FilesFlowTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    @MainActor
    private func el(_ app: XCUIApplication, _ id: String) -> XCUIElement { app.descendants(matching: .any)[id].firstMatch }

    @MainActor
    private func meta() -> XCUIApplication {
        let app = XCUIApplication()
        app.launchArguments = ["-DysonFakeMode", "-DysonFakeStart", "meta"]
        app.launch()
        XCTAssertTrue(el(app, "S6.d3a").waitForExistence(timeout: 15), "Meta transcript not shown")
        return app
    }

    /// Keeps a named screenshot in the result bundle (review evidence).
    @MainActor
    private func shot(_ app: XCUIApplication, _ name: String) {
        let a = XCTAttachment(screenshot: app.screenshot())
        a.name = name
        a.lifetime = .keepAlways
        add(a)
    }

    /// The action button (the feed is lazy and opens at its end: scroll up until it is there).
    @MainActor
    private func action(_ app: XCUIApplication, _ label: String) -> XCUIElement {
        let b = app.buttons[label].firstMatch
        let feed = el(app, "S6.d")
        // isHittable is true under the top bar too, and the feed spans the whole screen on iOS 27: scroll until the
        // button sits between the navigation bar and the composer area.
        func inFeed() -> Bool {
            guard b.exists else { return false }
            let top = app.navigationBars.firstMatch.frame.maxY + 8, bottom = app.frame.maxY * 0.7
            return b.frame.minY > top && b.frame.maxY < bottom
        }
        for _ in 0..<6 where !inFeed() {
            if b.exists && b.frame.minY > app.frame.midY { feed.swipeUp() } else { feed.swipeDown() }
        }
        XCTAssertTrue(b.waitForExistence(timeout: 5), "\(label) action missing")
        XCTAssertTrue(inFeed(), "\(label) action not scrolled into view")
        return b
    }

    @MainActor
    func testFileOpensAndCloses() {
        let app = meta()
        let readme = action(app, "README")
        shot(app, "ios476-actions")
        readme.tap()
        XCTAssertTrue(el(app, "S13").waitForExistence(timeout: 5), "viewer not shown")
        XCTAssertTrue(app.staticTexts["Dyson remote"].waitForExistence(timeout: 5), "markdown body missing")
        shot(app, "ios476-viewer")
        XCTAssertTrue(el(app, "S13.toggle").exists)
        el(app, "S13.close").tap()
        XCTAssertFalse(el(app, "S13").waitForExistence(timeout: 2))
    }

    @MainActor
    func testImageOpens() {
        let app = meta()
        action(app, "Photo").tap()
        XCTAssertTrue(el(app, "S13").waitForExistence(timeout: 5))
        // No media client in fake mode: either the picture or the media_error text.
        XCTAssertTrue(el(app, "S13.image").waitForExistence(timeout: 5) || el(app, "S13.image.failed").waitForExistence(timeout: 5))
    }

    @MainActor
    func testDirectoryNavigatesAndOpensAFile() {
        let app = meta()
        action(app, "Repo root").tap()
        XCTAssertTrue(el(app, "S13.dir").waitForExistence(timeout: 5), "directory sheet not shown")
        let folder = app.buttons.matching(identifier: "S13.dir.folder").firstMatch
        XCTAssertTrue(folder.waitForExistence(timeout: 5))
        folder.tap() // docs
        XCTAssertTrue(el(app, "S13.dir.parent").waitForExistence(timeout: 5))
        shot(app, "ios476-directory")
        XCTAssertTrue(el(app, "S13.dir.crumbs").buttons["docs"].exists, "breadcrumb missing docs")
        let folderInDocs = app.buttons.matching(identifier: "S13.dir.folder").firstMatch
        XCTAssertTrue(folderInDocs.waitForExistence(timeout: 5))
        folderInDocs.tap() // docs/remote
        let file = app.buttons.matching(identifier: "S13.dir.file").firstMatch
        XCTAssertTrue(file.waitForExistence(timeout: 5))
        file.tap()
        XCTAssertTrue(el(app, "S13").waitForExistence(timeout: 5), "viewer not shown over the sheet")
        el(app, "S13.close").tap()
        XCTAssertTrue(el(app, "S13.dir").waitForExistence(timeout: 5), "directory sheet should stay underneath")
    }

    @MainActor
    func testScratchOpens() {
        let app = meta()
        action(app, "Scratch notes").tap()
        XCTAssertTrue(el(app, "S13.scratch").waitForExistence(timeout: 5))
        XCTAssertTrue(app.staticTexts["Build notes"].waitForExistence(timeout: 5))
        shot(app, "ios476-scratch")
        el(app, "S13.scratch.close").tap()
    }

    @MainActor
    func testPcOnlyActionAndOrder() {
        let app = meta()
        _ = action(app, "README")
        let pc = app.buttons.matching(NSPredicate(format: "label CONTAINS 'Runs on PC only'")).firstMatch
        XCTAssertTrue(pc.exists, "PC-only action missing")
        let message = app.staticTexts["Plan 464 is ready. Pick what to open."]
        XCTAssertTrue(message.exists)
        XCTAssertLessThan(message.frame.midY, el(app, "S6.d10").frame.midY, "actions must sit under their message")
    }
}
