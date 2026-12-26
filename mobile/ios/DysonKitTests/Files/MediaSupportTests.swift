import AVFoundation
import Foundation
import Testing
@testable import DysonKit

@MainActor
struct MediaSupportTests {
    private func file(_ name: String, mime: String? = nil, kind: String = "video") throws -> WorkFileDto {
        let m = mime.map { "\"\($0)\"" } ?? "null"
        let json = #"{"relativePath":"media/\#(name)","fileName":"\#(name)","kind":"\#(kind)","contentType":\#(m),"size":10}"#
        return try JSONDecoder().decode(WorkFileDto.self, from: Data(json.utf8))
    }

    @Test func avFoundationContainersArePlayable() throws {
        for name in ["a.mp4", "a.m4v", "a.mov", "a.3gp", "a.mp3", "a.m4a", "a.aac", "a.wav", "a.aif", "a.aiff", "a.caf", "a.flac", "A.MP4", "x.y.Mov"] {
            #expect(MediaSupport.verdict(try file(name)) == .playable, "\(name)")
        }
    }

    @Test func knownUnplayableContainersAreUnplayable() throws {
        for name in ["a.avi", "a.wmv", "a.flv", "a.mpg", "a.mpeg", "a.wma", "a.webm", "a.mkv", "a.ogg", "a.oga", "a.opus", "a.weba", "a.amr", "a.xyz"] {
            #expect(MediaSupport.verdict(try file(name)) == .unplayable, "\(name)")
        }
    }

    @Test func aNameWithoutAnExtensionGoesByContentType() throws {
        #expect(MediaSupport.verdict(try file("clip", mime: "video/mp4")) == .playable)
        #expect(MediaSupport.verdict(try file("clip", mime: "video/quicktime")) == .playable)
        #expect(MediaSupport.verdict(try file("clip", mime: "Audio/MPEG; charset=x")) == .playable)
        #expect(MediaSupport.verdict(try file("clip", mime: "audio/x-wav")) == .playable)
        #expect(MediaSupport.verdict(try file("clip", mime: "video/x-msvideo")) == .unplayable)
        #expect(MediaSupport.verdict(try file("clip", mime: "audio/ogg")) == .unplayable)
        #expect(MediaSupport.verdict(try file("clip", mime: "application/octet-stream")) == .unknown)
        #expect(MediaSupport.verdict(try file("clip")) == .unknown)
        #expect(MediaSupport.verdict(try file("clip.", mime: "video/mp4")) == .playable) // a trailing dot is no extension
    }

    @Test func theExtensionBeatsTheContentType() throws {
        #expect(MediaSupport.verdict(try file("a.avi", mime: "video/mp4")) == .unplayable)
        #expect(MediaSupport.verdict(try file("a.mp4", mime: "application/octet-stream")) == .playable)
    }

    @Test func emptyFileNameFallsBackToTheRelativePathLeaf() throws {
        let json = #"{"relativePath":"media/deep/old.avi","fileName":"","kind":"video"}"#
        let f = try JSONDecoder().decode(WorkFileDto.self, from: Data(json.utf8))
        #expect(MediaSupport.verdict(f) == .unplayable)
    }

    @Test func fixtures() throws {
        let video: WorkFileDto = try TestFixtures.decode("hub-work-file-video")
        #expect(MediaSupport.verdict(video) == .playable)
        let avi: WorkFileDto = try TestFixtures.decode("hub-work-file-unplayable")
        #expect(MediaSupport.verdict(avi) == .unplayable)
    }

    /// A probe that never finishes counts as playable (the runtime error decides then); one that answers wins over the timeout.
    @Test func aProbeThatTimesOutIsPlayableAndAnAnswerWins() async {
        let started = Date()
        let hung = await MediaSupport.firstOrTimeout(.milliseconds(200), onTimeout: true) {
            try? await Task.sleep(for: .seconds(30))
            return false
        }
        #expect(hung)
        #expect(Date().timeIntervalSince(started) < 5)
        let answered = await MediaSupport.firstOrTimeout(.seconds(30), onTimeout: true) { false }
        #expect(!answered)
    }
}
