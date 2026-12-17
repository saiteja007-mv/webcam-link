import Foundation

public enum AnnexB {
    static let startCode: [UInt8] = [0, 0, 0, 1]

    /// Length-prefixed (AVCC/HVCC) NAL units → Annex-B start codes. `parameterSets` (VPS/SPS/PPS, raw NALs) go first;
    /// pass them for keyframes only.
    public static func fromAVCC(_ avcc: Data, nalLengthSize: Int = 4, parameterSets: [Data] = []) throws -> Data {
        guard (1...4).contains(nalLengthSize) else { throw ProtocolError.malformed("bad NAL length size") }
        var out = Data(capacity: avcc.count + parameterSets.reduce(0) { $0 + $1.count + 4 } + 64)
        for ps in parameterSets {
            out.append(contentsOf: startCode)
            out.append(ps)
        }
        let src = Data(avcc) // zero-based
        var i = 0
        while i < src.count {
            guard src.count - i >= nalLengthSize else { throw ProtocolError.malformed("truncated NAL length") }
            var n = 0
            for k in 0..<nalLengthSize { n = n << 8 | Int(src[i + k]) }
            i += nalLengthSize
            guard n <= src.count - i else { throw ProtocolError.malformed("NAL runs past the buffer") }
            out.append(contentsOf: startCode)
            out.append(src[i..<(i + n)])
            i += n
        }
        return out
    }
}
