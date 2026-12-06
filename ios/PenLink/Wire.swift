import Foundation

/// Wire format (little-endian): [u8 type][u32 payloadLength][payload]. See windows/PenLinkHost/Protocol.cs for the full table.
enum Msg: UInt8 {
    case hello = 1, config = 2, video = 3, pen = 4, pan = 5, zoom = 6, key = 7
    case requestKeyframe = 8, ping = 9, pong = 10, tap = 11
}

struct Packet {
    private(set) var bytes = Data()

    mutating func u8(_ v: UInt8) { bytes.append(v) }
    mutating func u16(_ v: UInt16) { var x = v.littleEndian; withUnsafeBytes(of: &x) { bytes.append(contentsOf: $0) } }
    mutating func u32(_ v: UInt32) { var x = v.littleEndian; withUnsafeBytes(of: &x) { bytes.append(contentsOf: $0) } }
    mutating func u64(_ v: UInt64) { var x = v.littleEndian; withUnsafeBytes(of: &x) { bytes.append(contentsOf: $0) } }
    mutating func f32(_ v: Float) { u32(v.bitPattern) }
}

extension Data {
    func byte(_ i: Int) -> UInt8 { self[startIndex + i] }
    func le16(_ i: Int) -> UInt16 { UInt16(byte(i)) | UInt16(byte(i + 1)) << 8 }
    func le32(_ i: Int) -> UInt32 { UInt32(le16(i)) | UInt32(le16(i + 2)) << 16 }
    func le64(_ i: Int) -> UInt64 { UInt64(le32(i)) | UInt64(le32(i + 4)) << 32 }
}

func frame(_ type: Msg, _ payload: Data) -> Data {
    var d = Data(capacity: 5 + payload.count)
    d.append(type.rawValue)
    var len = UInt32(payload.count).littleEndian
    withUnsafeBytes(of: &len) { d.append(contentsOf: $0) }
    d.append(payload)
    return d
}

/// Windows virtual-key codes used by the toolbar (the PC injects these as keyboard input).
enum VK {
    static let shift: UInt16 = 0x10, ctrl: UInt16 = 0x11, alt: UInt16 = 0x12
    static let tab: UInt16 = 0x09, space: UInt16 = 0x20
    static let openBracket: UInt16 = 0xDB, closeBracket: UInt16 = 0xDD   // US layout [ and ]
    static func letter(_ c: Character) -> UInt16 { UInt16(c.asciiValue ?? 0x41) }
    static func digit(_ n: Int) -> UInt16 { UInt16(0x30 + n) }
}
