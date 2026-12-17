import CoreMedia
import CoreVideo
import UIKit

/// Test frames for delay and A/V sync: the phone's host clock in milliseconds as big digits, and a full-white
/// frame at the start of every host-clock second (the same moment AudioCapture beeps). Capture queue only.
final class TestPattern {
    private var pool: CVPixelBufferPool?
    private var size = (w: 0, h: 0)

    func frame(w: Int, h: Int, ptsUs: Int64, frameUs: Int64) -> CVPixelBuffer? {
        if pool == nil || size != (w, h) {
            pool = BlurEffect.pool(w: w, h: h, format: kCVPixelFormatType_32BGRA)
            size = (w, h)
        }
        var buffer: CVPixelBuffer?
        guard let pool, CVPixelBufferPoolCreatePixelBuffer(nil, pool, &buffer) == kCVReturnSuccess, let buffer else { return nil }
        CVPixelBufferLockBaseAddress(buffer, [])
        defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        guard let ctx = CGContext(data: CVPixelBufferGetBaseAddress(buffer), width: w, height: h, bitsPerComponent: 8,
                                  bytesPerRow: CVPixelBufferGetBytesPerRow(buffer), space: CGColorSpaceCreateDeviceRGB(),
                                  bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
        else { return nil }
        let flash = ptsUs % 1_000_000 < frameUs
        ctx.setFillColor(flash ? UIColor.white.cgColor : UIColor.black.cgColor)
        ctx.fill(CGRect(x: 0, y: 0, width: w, height: h))
        if !flash {
            let ms = ptsUs / 1000
            let text = String(format: "%d.%03d", Int(ms / 1000 % 100_000), Int(ms % 1000)) as NSString
            let font = UIFont.monospacedDigitSystemFont(ofSize: CGFloat(min(w, h)) / 5, weight: .bold)
            let attrs: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: UIColor.white]
            let box = text.size(withAttributes: attrs)
            ctx.translateBy(x: 0, y: CGFloat(h))
            ctx.scaleBy(x: 1, y: -1)
            UIGraphicsPushContext(ctx)
            text.draw(at: CGPoint(x: (CGFloat(w) - box.width) / 2, y: (CGFloat(h) - box.height) / 2), withAttributes: attrs)
            // A progress bar across the second makes dropped frames easy to see.
            let p = CGFloat(ptsUs % 1_000_000) / 1_000_000
            UIColor.systemYellow.setFill()
            UIRectFill(CGRect(x: 0, y: CGFloat(h) - CGFloat(h) / 20, width: CGFloat(w) * p, height: CGFloat(h) / 20))
            UIGraphicsPopContext()
        }
        return buffer
    }
}
