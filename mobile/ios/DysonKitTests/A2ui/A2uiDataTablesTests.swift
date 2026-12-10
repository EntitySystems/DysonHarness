import CoreGraphics
import Foundation
import Testing
@testable import DysonKit

/// Pure logic of the Data and Table groups (`A2uiTableMath`, `A2uiDataMath`, `A2uiMapMath`): mobile limits from PARITY.md.
struct A2uiDataTablesTests {
    // MARK: Width weights

    @Test func columnsShareTheWidthByContentWithEightyPointMinimum() throws {
        let weights = [A2uiTableMath.columnWeight(["A", "1"]), A2uiTableMath.columnWeight(["Description", "a much longer cell text"])]
        let widths = try #require(A2uiTableMath.fitColumnWidths(390, weights))
        #expect(abs(widths.reduce(0, +) - 389.5) < 0.001)
        #expect(widths[1] > widths[0])
        #expect(widths.allSatisfy { $0 >= 80 })
    }

    @Test func columnsThatCannotFitScrollAtFixedWidth() {
        #expect(A2uiTableMath.fitColumnWidths(390, Array(repeating: 8, count: 6)) == nil)
        #expect(A2uiTableMath.fitColumnWidths(390, []) == nil)
        #expect(A2uiTableMath.fitColumnWidths(nil, [1]) == nil)
        #expect(A2uiTableMath.columnWidths(390, Array(repeating: 8, count: 6)) == Array(repeating: 120, count: 6))
    }

    @Test func columnWeightIsLongestTextClamped() {
        #expect(A2uiTableMath.columnWeight([]) == 6)
        #expect(A2uiTableMath.columnWeight(["ab"]) == 6)
        #expect(A2uiTableMath.columnWeight(["abcdefghij", "x"]) == 10)
        #expect(A2uiTableMath.columnWeight([String(repeating: "x", count: 99)]) == 40)
    }

    @Test func colSpanIsAnIntegralWidthMultiple() {
        #expect(A2uiTableMath.span(nil) == 1)
        #expect(A2uiTableMath.span(2) == 2)
        #expect(A2uiTableMath.span(1.5) == 1)
        #expect(A2uiTableMath.span(0) == 1)
        #expect(A2uiTableMath.span(99) == 20)
    }

    @Test func comparisonOptionsShareWhatTheFeatureColumnLeaves() {
        #expect(A2uiTableMath.optionWidth(390, count: 2) == 139)
        #expect(A2uiTableMath.optionWidth(390, count: 8) == 100)
        #expect(A2uiTableMath.optionWidth(nil, count: 2) == 100)
    }

    // MARK: `_` wrapping

    @Test func underscoreTokensGetBreakOpportunities() {
        #expect(A2uiTableMath.softWrap("NS_MEDIA_FAIL") == "NS_\u{200B}MEDIA_\u{200B}FAIL")
        #expect(A2uiTableMath.softWrap("plain") == "plain")
    }

    // MARK: Cells, filter, sort, paging

    @Test func displayFormatsCells() {
        #expect(A2uiTableMath.display(.bool(true), format: nil).text == "Yes")
        #expect(A2uiTableMath.display(.string("1.5"), format: "currency").text == "$1.50")
        #expect(A2uiTableMath.display(.int(1234), format: nil) == A2uiCell(text: "1,234", number: 1234))
        #expect(A2uiTableMath.display(.string("abc"), format: "number") == A2uiCell(text: "abc", number: nil))
        #expect(A2uiTableMath.display(.null, format: nil) == .empty)
        #expect(A2uiTableMath.display(.object([:]), format: nil) == .empty)
    }

    @Test func sortIsNumericWithEmptyCellsLast() {
        let column = [A2uiCell(text: "2", number: 2), A2uiCell(text: "10", number: 10), .empty]
        #expect(A2uiTableMath.sortCells(column, descending: false) == [0, 1, 2])
        #expect(A2uiTableMath.sortCells(column, descending: true) == [1, 0, 2])
        let text = [A2uiCell(text: "b", number: nil), A2uiCell(text: "A", number: nil), A2uiCell(text: "10", number: 10)]
        #expect(A2uiTableMath.sortCells(text, descending: false) == [2, 1, 0])
    }

    @Test func filterIsTrimmedAndCaseInsensitive() {
        let rows = [[A2uiCell(text: "x", number: nil)], [A2uiCell(text: "Beta", number: nil)]]
        #expect(A2uiTableMath.filterRows(rows, " BET ") == [1])
        #expect(A2uiTableMath.filterRows(rows, "  ") == [0, 1])
        #expect(A2uiTableMath.filterRows(rows, nil) == [0, 1])
    }

    @Test func queryRowsFiltersSortsAndPages() {
        let rows = ["alpha", "beta", "gamma"].map { [A2uiCell(text: $0, number: nil)] }
        let first = A2uiTableMath.queryRows(rows, query: nil, sortColumn: -1, descending: false, page: 0, pageSize: 2)
        #expect(first == A2uiTablePage(rows: [0, 1], matches: 3, page: 0, pageCount: 2))
        let second = A2uiTableMath.queryRows(rows, query: "", sortColumn: -1, descending: false, page: 5, pageSize: 2)
        #expect(second == A2uiTablePage(rows: [2], matches: 3, page: 1, pageCount: 2))
        let sorted = A2uiTableMath.queryRows(rows, query: nil, sortColumn: 0, descending: true, page: 0, pageSize: 0)
        #expect(sorted.rows == [2, 1, 0])
        #expect(sorted.pageCount == 1)
        let none = A2uiTableMath.queryRows(rows, query: "zzz", sortColumn: 0, descending: false, page: 3, pageSize: 2)
        #expect(none == A2uiTablePage(rows: [], matches: 0, page: 0, pageCount: 1))
    }

    @Test func pageSizeIsIntegralAndClamped() {
        #expect(A2uiTableMath.pageSize(nil) == 0)
        #expect(A2uiTableMath.pageSize(2.5) == 0)
        #expect(A2uiTableMath.pageSize(0) == 1)
        #expect(A2uiTableMath.pageSize(500) == 100)
    }

    // MARK: Map projection (same numbers as the `mapPlot` cases of a2ui-chart-cases.json)

    @Test func mapPlotMatchesTheEngine() {
        func near(_ p: CGPoint, _ x: Double, _ y: Double) -> Bool { abs(Double(p.x) - x) < 0.01 && abs(Double(p.y) - y) < 0.01 }
        #expect(A2uiMapMath.plot([]).isEmpty)
        let one = A2uiMapMath.plot([(1.5, 2.5)])
        #expect(near(one[0], 120, 70))
        let two = A2uiMapMath.plot([(0, 0), (10, 10)])
        #expect(near(two[0], 64.21, 126) && near(two[1], 175.79, 14))
        let cities = A2uiMapMath.plot([(37.77, -122.42), (40.71, -74.0), (34.05, -118.24)])
        #expect(near(cities[0], 14, 67.85) && near(cities[1], 226, 51.65) && near(cities[2], 32.3, 88.35))
    }

    @Test func mapTapPicksTheNearestMarkerWithinReach() {
        let points = [CGPoint(x: 60, y: 70), CGPoint(x: 180, y: 70)]
        let size = CGSize(width: 480, height: 280) // 2x the plot box
        #expect(A2uiMapMath.hit(points, tap: CGPoint(x: 350, y: 150), size: size) == 1)
        #expect(A2uiMapMath.hit(points, tap: CGPoint(x: 125, y: 135), size: size) == 0)
        #expect(A2uiMapMath.hit(points, tap: CGPoint(x: 240, y: 0), size: size) == nil)
    }

    @Test func coordinatesKeepFourDecimals() {
        #expect(A2uiDataMath.coord(1.5) == "1.5")
        #expect(A2uiDataMath.coord(-122.41942) == "-122.4194")
        #expect(A2uiDataMath.coord(10) == "10")
    }

    // MARK: Rating, avatar, status, columns

    @Test func ratingStarsHaveHalves() {
        #expect(A2uiDataMath.stars(4.5) == [2, 2, 2, 2, 1])
        #expect(A2uiDataMath.stars(4.24) == [2, 2, 2, 2, 0])
        #expect(A2uiDataMath.stars(4.25) == [2, 2, 2, 2, 1])
        #expect(A2uiDataMath.stars(0) == [0, 0, 0, 0, 0])
        #expect(A2uiDataMath.stars(9) == [2, 2, 2, 2, 2])
        #expect(A2uiDataMath.stars(.nan) == [0, 0, 0, 0, 0])
    }

    @Test func avatarInitialsAndColour() {
        #expect(A2uiDataMath.initials("ada lovelace") == "AL")
        #expect(A2uiDataMath.initials("  ") == "?")
        #expect(A2uiDataMath.initials("Grace Brewster Hopper") == "GB")
        // FNV-1a over UTF-16, modulo 6 (desktop / Android values).
        #expect(A2uiDataMath.colorIndex("Ada Lovelace") == 2)
        #expect(A2uiDataMath.colorIndex(" ADA ") == 1)
    }

    @Test func timelineStatusSynonyms() {
        #expect(A2uiDataMath.status(" Completed ") == "done")
        #expect(A2uiDataMath.status("in_progress") == "active")
        #expect(A2uiDataMath.status("todo") == "pending")
        #expect(A2uiDataMath.status("failure") == "error")
        #expect(A2uiDataMath.status("whatever") == "default")
    }

    @Test func keyValueListIsOneColumnBelow600() {
        #expect(A2uiDataMath.keyValueColumns(width: 390, requested: 3) == 1)
        #expect(A2uiDataMath.keyValueColumns(width: 700, requested: 3) == 3)
        #expect(A2uiDataMath.keyValueColumns(width: 700, requested: 9) == 3)
        #expect(A2uiDataMath.keyValueColumns(width: 700, requested: nil) == 1)
    }
}
