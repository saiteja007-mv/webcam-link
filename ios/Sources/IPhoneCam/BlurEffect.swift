import CoreImage
import CoreVideo
import Metal
import Vision

/// Background blur: person mask from Vision on a small copy, a blurred frame blended through it,
/// rendered on the GPU into a pooled buffer of the same format. Capture queue only. Not used when blur is 0.
final class BlurEffect {
    private let context: CIContext = {
        if let device = MTLCreateSystemDefaultDevice() { return CIContext(mtlDevice: device, options: [.cacheIntermediates: false]) }
        return CIContext()
    }()
    private let request: VNGeneratePersonSegmentationRequest = {
        let r = VNGeneratePersonSegmentationRequest()
        r.qualityLevel = .balanced
        r.outputPixelFormat = kCVPixelFormatType_OneComponent8
        return r
    }()
    private let sequence = VNSequenceRequestHandler()
    private var smallPool: CVPixelBufferPool?
    private var outPool: CVPixelBufferPool?
    private var outKey = (w: 0, h: 0, format: OSType(0))
    private var mask: CIImage?
    private var maskTime = 0.0

    func apply(_ input: CVPixelBuffer, amount: Double, time: Double) -> CVPixelBuffer {
        let w = CVPixelBufferGetWidth(input), h = CVPixelBufferGetHeight(input)
        let image = CIImage(cvPixelBuffer: input)
        // The mask is recomputed at most ~30 times a second; in between the last one is reused.
        if mask == nil || time - maskTime > 0.03 || time < maskTime {
            if let m = segment(image, w: w, h: h) { mask = m; maskTime = time }
        }
        guard let mask, let out = outputBuffer(like: input) else { return input }
        let sx = Double(w) / mask.extent.width, sy = Double(h) / mask.extent.height
        let fullMask = mask.transformed(by: CGAffineTransform(scaleX: sx, y: sy))
        let sigma = max(1, amount * 24 * Double(max(w, h)) / 1920)
        let blurred = image.clampedToExtent().applyingGaussianBlur(sigma: sigma).cropped(to: image.extent)
        let composed = image.applyingFilter("CIBlendWithMask", parameters: [
            kCIInputBackgroundImageKey: blurred,
            kCIInputMaskImageKey: fullMask,
        ])
        context.render(composed, to: out)
        CVBufferPropagateAttachments(input, out)
        return out
    }

    /// Person mask (white = person) at reduced size.
    private func segment(_ image: CIImage, w: Int, h: Int) -> CIImage? {
        let scale = min(1, 640 / Double(max(w, h)))
        let sw = Int(Double(w) * scale), sh = Int(Double(h) * scale)
        if smallPool == nil { smallPool = Self.pool(w: sw, h: sh, format: kCVPixelFormatType_32BGRA) }
        var small: CVPixelBuffer?
        guard let smallPool, CVPixelBufferPoolCreatePixelBuffer(nil, smallPool, &small) == kCVReturnSuccess, let small,
              CVPixelBufferGetWidth(small) == sw, CVPixelBufferGetHeight(small) == sh else {
            self.smallPool = nil
            return nil
        }
        context.render(image.transformed(by: CGAffineTransform(scaleX: scale, y: scale)), to: small)
        do {
            try sequence.perform([request], on: small)
        } catch {
            return nil
        }
        guard let result = request.results?.first?.pixelBuffer else { return nil }
        return CIImage(cvPixelBuffer: result)
    }

    private func outputBuffer(like input: CVPixelBuffer) -> CVPixelBuffer? {
        let key = (w: CVPixelBufferGetWidth(input), h: CVPixelBufferGetHeight(input),
                   format: CVPixelBufferGetPixelFormatType(input))
        if outPool == nil || outKey != key {
            outPool = Self.pool(w: key.w, h: key.h, format: key.format)
            outKey = key
            smallPool = nil
            mask = nil
        }
        var out: CVPixelBuffer?
        guard let outPool, CVPixelBufferPoolCreatePixelBuffer(nil, outPool, &out) == kCVReturnSuccess else { return nil }
        return out
    }

    static func pool(w: Int, h: Int, format: OSType) -> CVPixelBufferPool? {
        let attrs: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: format,
            kCVPixelBufferWidthKey: w,
            kCVPixelBufferHeightKey: h,
            kCVPixelBufferIOSurfacePropertiesKey: [:] as [CFString: Any],
            kCVPixelBufferMetalCompatibilityKey: true,
        ]
        var pool: CVPixelBufferPool?
        CVPixelBufferPoolCreate(nil, [kCVPixelBufferPoolMinimumBufferCountKey: 4] as CFDictionary, attrs as CFDictionary, &pool)
        return pool
    }
}
