import XCTest

final class LaunchTests: XCTestCase {
    @MainActor
    func testLaunchShowsHosts() {
        let app = XCUIApplication()
        app.launchArguments = ["-DysonFakeMode"]
        app.launch()
        XCTAssertTrue(app.descendants(matching: .any)["S1"].waitForExistence(timeout: 10))
    }
}
