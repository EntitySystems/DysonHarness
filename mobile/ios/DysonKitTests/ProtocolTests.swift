import Foundation
import Testing
@testable import DysonKit

struct HubFramingTests {
    @Test func handshakeIsJsonProtocolOneWithSeparator() {
        #expect(HubFraming.handshake == Data(#"{"protocol":"json","version":1}"#.utf8) + [0x1E])
    }

    @Test func frameAppendsSeparatorAndGuardsSize() throws {
        #expect(try HubFraming.frame(Data("{}".utf8)) == Data("{}".utf8) + [0x1E])
        #expect(try HubFraming.frame(Data(count: Contract.maxSendBytes - 1)).count == Contract.maxSendBytes)
        #expect(throws: HubFramingError.self) { try HubFraming.frame(Data(count: Contract.maxSendBytes)) }
    }

    @Test func bufferSplitsManyFramesAndKeepsTail() {
        var b = HubFrameBuffer()
        let frames = b.append(Data(#"{"a":1}"#.utf8) + [0x1E] + Data(#"{"b":2}"#.utf8) + [0x1E] + Data(#"{"c"#.utf8))
        #expect(frames.map { String(decoding: $0, as: UTF8.self) } == [#"{"a":1}"#, #"{"b":2}"#])
        #expect(b.append(Data(#"":3}"#.utf8)).isEmpty)
        #expect(b.append(Data([0x1E, 0x1E])).map { String(decoding: $0, as: UTF8.self) } == [#"{"c":3}"#]) // empty frames dropped
    }
}

struct HubMessageTests {
    private func parse(_ s: String) -> HubMessage? { HubMessage.parse(Data(s.utf8)) }

    @Test func parsesInvocationCompletionPingAndClose() {
        #expect(parse(#"{"type":1,"target":"TurnUpserted","arguments":["s1",{"id":"t"}]}"#)
            == .invocation(invocationId: nil, target: "TurnUpserted", arguments: [.string("s1"), .object(["id": .string("t")])]))
        #expect(parse(#"{"type":3,"invocationId":"7","result":[1,2]}"#) == .completion(invocationId: "7", result: .array([.int(1), .int(2)]), error: nil))
        #expect(parse(#"{"type":3,"invocationId":"8","error":"boom"}"#) == .completion(invocationId: "8", result: nil, error: "boom"))
        #expect(parse(#"{"type":6}"#) == .ping)
        #expect(parse(#"{"type":7,"error":"bye"}"#) == .close(error: "bye"))
        #expect(parse(#"{"type":7}"#) == .close(error: nil))
    }

    @Test func unknownTypeAndMalformedFramesAreNil() {
        #expect(parse(#"{"type":2,"invocationId":"1","item":{}}"#) == nil)
        #expect(parse(#"{"type":1}"#) == nil)
        #expect(parse("not json") == nil)
        #expect(parse("[]") == nil)
    }

    @Test func handshakeResponse() {
        func err(_ s: String) -> HubHandshakeError? {
            if case .failure(let e) = HubMessage.parseHandshakeResponse(Data(s.utf8)) { e } else { nil }
        }
        #expect(err("{}") == nil)
        #expect(err(#"{"error":"nope"}"#) == .rejected("nope"))
        #expect(err("x") == .malformed)
    }

    @Test func invocationEncodesPositionalArgsWithExplicitNulls() throws {
        let data = try HubMessage.encodeInvocation(invocationId: "1", target: "SendPrompt", arguments: [.string("s"), JSONValue.string(nil as String?), .int(2), .bool(true)])
        #expect(data.last == 0x1E)
        #expect(String(decoding: data.dropLast(), as: UTF8.self) == #"{"arguments":["s",null,2,true],"invocationId":"1","target":"SendPrompt","type":1}"#)
        #expect(try HubMessage.encodePing() == Data(#"{"type":6}"#.utf8) + [0x1E])
    }
}

struct FingerprintTests {
    @Test func sha256Hex() {
        #expect(Fingerprint.sha256Hex(Data("abc".utf8)) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
    }

    @Test func validityAndCaseInsensitiveMatch() {
        let fp = String(repeating: "ab", count: 32)
        #expect(Fingerprint.isValid(fp) && Fingerprint.isValid(fp.uppercased()))
        #expect(!Fingerprint.isValid(String(fp.dropLast())) && !Fingerprint.isValid(String(repeating: "z", count: 64)))
        #expect(Fingerprint.matches(fp, fp.uppercased()))
        #expect(!Fingerprint.matches(fp, String(repeating: "ab", count: 31) + "ac") && !Fingerprint.matches(fp, ""))
    }

    @Test func groupedLinesAreFourByFour() {
        let lines = Fingerprint.groupedLines(String(repeating: "0123456789ABCDEF", count: 4))
        #expect(lines.count == 4)
        #expect(lines[0] == "0123 4567 89ab cdef")
    }
}

struct BackoffTests {
    @Test func fullJitterGrowsAndCaps() {
        #expect(Backoff.delay(attempt: 0, random: { 0.5 }) == 0.5)
        #expect(Backoff.delay(attempt: 3, random: { 1 }) == 8)
        #expect(Backoff.delay(attempt: 4, random: { 1 }) == 16)
        #expect(Backoff.delay(attempt: 5, random: { 1 }) == 30)
        #expect(Backoff.delay(attempt: 500, random: { 0.5 }) == 15)
        #expect(Backoff.delay(attempt: 3, random: { 0 }) == 0)
        #expect(Backoff.delay(attempt: -2, random: { 1 }) == 1)
    }
}

struct ApiCompatibilityTests {
    @Test func majorMustMatch() {
        #expect(ApiCompatibility.check(serverApi: 1) == .compatible)
        #expect(ApiCompatibility.check(serverApi: 2) == .updateApp)
        #expect(ApiCompatibility.check(serverApi: 0) == .updateDesktop)
        #expect(ApiCompatibility.check(serverApi: nil) == .updateDesktop)
        #expect(ApiCompatibility.check(serverApi: 3, appMajor: 3) == .compatible)
    }
}

struct TxtRecordTests {
    @Test func everyFixtureCase() throws {
        let root = try TestFixtures.decode(JSONValue.self, "txt-records")
        let cases = try #require(root["cases"]?.array)
        #expect(cases.count > 10)
        for c in cases {
            let name = c["name"]?.string ?? "?"
            let txt = (c["txt"]?.object ?? [:]).compactMapValues { $0.string }
            let expect = try #require(c["expect"], "\(name)")
            let info = TxtRecord.parse(serviceName: c["serviceName"]?.string ?? "", txt: txt)
            if expect["valid"]?.bool == false {
                #expect(info == nil, "\(name)")
                continue
            }
            let i = try #require(info, "\(name)")
            #expect(i.compatible == expect["compatible"]?.bool, "\(name)")
            #expect(i.id == expect["id"]?.string && i.name == expect["name"]?.string, "\(name)")
            #expect(i.api == expect["api"]?.int, "\(name)")
            #expect(i.fp == expect["fp"]?.string, "\(name)")
            #expect(i.incompatible?.rawValue == expect["incompatibleReason"]?.string, "\(name)")
        }
    }

    @Test func oversizedValueCountsAsAbsent() {
        #expect(TxtRecord.parse(serviceName: "x", txt: ["id": String(repeating: "a", count: 257)]) == nil)
        let fp = String(repeating: "a", count: 64)
        let i = TxtRecord.parse(serviceName: "svc", txt: ["id": "1", "api": "1", "tls": "1", "fp": fp, "name": String(repeating: "n", count: 300)])
        #expect(i?.name == "svc" && i?.compatible == true)
    }
}

struct ContractTests {
    @Test func ticketAndTokenValidation() {
        #expect(Contract.isValidTicketId(String(repeating: "a", count: 43)) && Contract.isValidTicketId(String(repeating: "-", count: 43)))
        #expect(!Contract.isValidTicketId(String(repeating: "a", count: 42)) && !Contract.isValidTicketId(String(repeating: "a", count: 42) + "/"))
        #expect(Contract.isValidToken("dyson1.abc") && !Contract.isValidToken("abc"))
        #expect(!Contract.isValidToken("dyson1." + String(repeating: "a", count: 4096)))
    }

    @Test func deviceNameSanitizing() {
        #expect(Contract.sanitizeDeviceName("  Jay's iPhone \n") == "Jay's iPhone")
        #expect(Contract.sanitizeDeviceName("a\u{202E}b\u{0007}c") == "abc")
        #expect(Contract.sanitizeDeviceName("   ") == nil)
        #expect(Contract.sanitizeDeviceName(String(repeating: "x", count: 65)) == nil)
        #expect(Contract.sanitizeDeviceName(String(repeating: "x", count: 64)) != nil)
    }

    @Test func deviceNameLengthIsCountedInUtf16LikeTheServer() {
        #expect(Contract.sanitizeDeviceName(String(repeating: "😀", count: 32)) != nil) // 64 UTF-16 units
        #expect(Contract.sanitizeDeviceName(String(repeating: "😀", count: 33)) == nil) // 66 units, 33 characters
        let family = "👨‍👩‍👧‍👦" // 1 character, 11 UTF-16 units
        #expect(Contract.sanitizeDeviceName(String(repeating: family, count: 6)) == nil)
        #expect(Contract.sanitizeDeviceName(String(repeating: family, count: 5)) != nil)
    }
}
