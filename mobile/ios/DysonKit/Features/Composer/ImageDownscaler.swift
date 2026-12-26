import Foundation
import ImageIO
import UIKit

/// An attached image, already downscaled and JPEG-encoded. `thumbJPEG` is a small JPEG for the composer strip only.
nonisolated struct PreparedImage: Equatable, Sendable, Identifiable {
    var id: String
    var fileName: String
    var dataBase64: String
    var thumbJPEG: Data?
}

nonisolated struct PreparedBatch: Equatable, Sendable {
    var images: [PreparedImage]
    /// Inputs that could not be read as an image.
    var failed: Int
}

/// C23 image preparation: longest edge 1600, JPEG, and the whole prompt's base64 under the hub's 8 MB message guard.
nonisolated enum ImageDownscaler {
    static let maxEdge = 1600
    static let startQuality: CGFloat = 0.85
    static let minQuality: CGFloat = 0.3
    static let thumbEdge = 192
    static let maxImages = 4
    /// The hub drops a message over 8 MB, so the base64 of one prompt's images stays under this, with room for the envelope.
    static let maxTotalBase64Chars = 7 * 1024 * 1024

    /// Size with the longest edge capped at `maxEdge`; never upscales.
    static func scaledSize(width: Int, height: Int, maxEdge: Int = ImageDownscaler.maxEdge) -> (width: Int, height: Int) {
        let longest = max(width, height)
        if longest <= maxEdge || longest <= 0 { return (width, height) }
        let f = Double(maxEdge) / Double(longest)
        return (max(1, Int((Double(width) * f).rounded())), max(1, Int((Double(height) * f).rounded())))
    }

    /// `current` plus the longest prefix of `picked` that keeps the total base64 within `budget` and `maxImages`.
    static func fit(current: [PreparedImage], picked: [PreparedImage], budget: Int = maxTotalBase64Chars) -> [PreparedImage] {
        var out = current
        var total = current.reduce(0) { $0 + $1.dataBase64.count }
        for img in picked {
            if out.count >= maxImages || total + img.dataBase64.count > budget { break }
            out.append(img)
            total += img.dataBase64.count
        }
        return out
    }

    /// Decodes each input (picker data), downscales to `maxEdge` and JPEG-encodes at `startQuality`; when the batch's total base64
    /// exceeds `budget` the quality steps down (0.1 at a time, to `minQuality`) until it fits. Blocking: call off the main actor.
    static func prepare(_ inputs: [Data], budget: Int = maxTotalBase64Chars, firstNumber: Int = 1) -> PreparedBatch {
        var scaled: [UIImage] = []
        var failed = 0
        for d in inputs {
            if let img = decodeScaled(d) { scaled.append(img) } else { failed += 1 }
        }
        var quality = startQuality
        var encoded: [Data] = scaled.map { jpeg($0, quality) }
        // Never below `minQuality`: the last step lands exactly on it.
        while quality > minQuality + 0.001, encoded.reduce(0, { $0 + base64Length($1.count) }) > budget {
            quality = max(minQuality, quality - 0.1)
            encoded = scaled.map { jpeg($0, quality) }
        }
        let images = zip(scaled, encoded).enumerated().map { i, pair in
            PreparedImage(
                id: UUID().uuidString, fileName: "photo-\(firstNumber + i).jpg", dataBase64: pair.1.base64EncodedString(),
                thumbJPEG: jpeg(thumb(pair.0), 0.7))
        }
        return PreparedBatch(images: images, failed: failed)
    }

    static func base64Length(_ bytes: Int) -> Int { (bytes + 2) / 3 * 4 }

    private static func render(_ img: UIImage, to size: CGSize) -> UIImage {
        let format = UIGraphicsImageRendererFormat.default()
        format.scale = 1
        format.opaque = true
        return UIGraphicsImageRenderer(size: size, format: format).image { ctx in
            UIColor.white.setFill()
            ctx.fill(CGRect(origin: .zero, size: size))
            img.draw(in: CGRect(origin: .zero, size: size)) // applies the EXIF orientation
        }
    }

    /// Decodes straight to at most `maxEdge` with ImageIO (a 48 MP photo is never decoded at full size), EXIF orientation applied,
    /// then flattened onto white. A smaller picture keeps its size (ImageIO would upscale it to the max). nil = not an image.
    private static func decodeScaled(_ data: Data) -> UIImage? {
        guard let src = CGImageSourceCreateWithData(data as CFData, nil),
              let props = CGImageSourceCopyPropertiesAtIndex(src, 0, nil) as? [CFString: Any],
              let w = props[kCGImagePropertyPixelWidth] as? Int, let h = props[kCGImagePropertyPixelHeight] as? Int,
              w > 0, h > 0 else { return nil }
        let opts: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: min(maxEdge, max(w, h)),
        ]
        guard let cg = CGImageSourceCreateThumbnailAtIndex(src, 0, opts as CFDictionary), cg.width > 0, cg.height > 0 else { return nil }
        let s = scaledSize(width: cg.width, height: cg.height)
        return render(UIImage(cgImage: cg), to: CGSize(width: s.width, height: s.height))
    }

    private static func thumb(_ img: UIImage) -> UIImage {
        let s = scaledSize(width: Int(img.size.width), height: Int(img.size.height), maxEdge: thumbEdge)
        return render(img, to: CGSize(width: s.width, height: s.height))
    }

    private static func jpeg(_ img: UIImage, _ quality: CGFloat) -> Data { img.jpegData(compressionQuality: quality) ?? Data() }
}
