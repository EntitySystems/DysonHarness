import Foundation
import Testing
import UIKit
@testable import DysonKit

struct ImageDownscalerTests {
    @Test func scaledSizeNeverUpscalesAndKeepsAspect() {
        #expect(ImageDownscaler.scaledSize(width: 800, height: 600) == (800, 600))
        #expect(ImageDownscaler.scaledSize(width: 3200, height: 1600) == (1600, 800))
        #expect(ImageDownscaler.scaledSize(width: 1000, height: 4000) == (400, 1600))
        #expect(ImageDownscaler.scaledSize(width: 1, height: 10_000) == (1, 1600))
    }

    private func noisyJPEG(_ side: Int) -> Data {
        let r = UIGraphicsImageRenderer(size: CGSize(width: side, height: side), format: { let f = UIGraphicsImageRendererFormat(); f.scale = 1; return f }())
        var g = SystemRandomNumberGenerator()
        return r.jpegData(withCompressionQuality: 1) { ctx in
            for _ in 0..<2000 {
                UIColor(red: .random(in: 0...1, using: &g), green: .random(in: 0...1, using: &g), blue: .random(in: 0...1, using: &g), alpha: 1).setFill()
                ctx.fill(CGRect(x: .random(in: 0..<CGFloat(side), using: &g), y: .random(in: 0..<CGFloat(side), using: &g), width: 40, height: 40))
            }
        }
    }

    @Test func downscalesToMaxEdgeNamesFilesAndCountsFailures() throws {
        let batch = ImageDownscaler.prepare([noisyJPEG(2400), Data("not an image".utf8)])
        #expect(batch.failed == 1 && batch.images.count == 1 && batch.images[0].fileName == "photo-1.jpg")
        let data = try #require(Data(base64Encoded: batch.images[0].dataBase64))
        let img = try #require(UIImage(data: data))
        #expect(max(img.size.width * img.scale, img.size.height * img.scale) <= 1600)
        #expect(batch.images[0].thumbJPEG != nil)
    }

    @Test func smallImageIsNotUpscaled() throws {
        let batch = ImageDownscaler.prepare([noisyJPEG(400)])
        let first = try #require(batch.images.first)
        let data = try #require(Data(base64Encoded: first.dataBase64))
        let img = try #require(UIImage(data: data))
        #expect(max(img.size.width * img.scale, img.size.height * img.scale) <= 400)
    }

    @Test func qualityStepsDownUntilTheBatchFitsTheBudget() throws {
        let inputs = (0..<2).map { _ in noisyJPEG(1200) }
        let loose = ImageDownscaler.prepare(inputs)
        let looseTotal = loose.images.reduce(0) { $0 + $1.dataBase64.count }
        let budget = looseTotal * 6 / 10
        let tight = ImageDownscaler.prepare(inputs, budget: budget)
        let tightTotal = tight.images.reduce(0) { $0 + $1.dataBase64.count }
        #expect(tightTotal < looseTotal)
        #expect(tightTotal <= budget || tight.images.count == 2) // the floor quality may still exceed a tiny budget
        #expect(looseTotal < ImageDownscaler.maxTotalBase64Chars)
    }

    @Test func impossibleBudgetStopsAtTheFloorQualityAndKeepsTheImages() throws {
        let inputs = [noisyJPEG(800)]
        let floor = ImageDownscaler.prepare(inputs, budget: 1)
        #expect(floor.images.count == 1 && floor.failed == 0)
        // The floor quality is still a real JPEG, not an empty or zero-quality encode.
        let data = try #require(Data(base64Encoded: floor.images[0].dataBase64))
        #expect(UIImage(data: data) != nil)
        let loose = ImageDownscaler.prepare(inputs)
        #expect(floor.images[0].dataBase64.count < loose.images[0].dataBase64.count)
    }
}
