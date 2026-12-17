import CoreMedia
import Foundation
import IPhoneCamCore
import Synchronization
import VideoToolbox

/// Real-time HEVC (H.264 if HEVC can't be made) encoder. Output is a §6 Video payload: Annex-B with the
/// parameter sets in front of every keyframe, PTS in host-clock µs. Used only from the capture queue;
/// the output handler runs on a VideoToolbox thread.
final class VideoEncoder: @unchecked Sendable {
    private var session: VTCompressionSession?
    private var size = (w: 0, h: 0)
    private var fps = 30
    private var bitrate = 8_000_000
    private var keyInterval = 60
    private var forceKey = true
    /// Set by the output handler when VideoToolbox reports an error; the next frame rebuilds the session.
    private let failed = Atomic<Bool>(false)
    private(set) var hevc = true

    /// payload, isKeyframe
    var onPayload: @Sendable (Data, Bool) -> Void = { _, _ in }

    func configure(fps: Int, bitrate: Int, keyframeInterval: Int) {
        let fpsChanged = fps != self.fps || keyframeInterval != keyInterval
        self.fps = fps
        keyInterval = keyframeInterval
        if bitrate != self.bitrate {
            self.bitrate = bitrate
            if let session { setBitrate(session) }
        }
        if fpsChanged { invalidate() }
    }

    func forceKeyframe() { forceKey = true }

    func invalidate() {
        if let session {
            VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid)
            VTCompressionSessionInvalidate(session)
        }
        session = nil
        forceKey = true
    }

    func encode(_ buffer: CVPixelBuffer, pts: CMTime) {
        let w = CVPixelBufferGetWidth(buffer), h = CVPixelBufferGetHeight(buffer)
        // An invalidated session (-12903, -12911 after a media reset or GPU hiccup) never recovers: rebuild it.
        if failed.exchange(false, ordering: .relaxed) || session == nil || size != (w, h) {
            invalidate()
            session = makeSession(w: w, h: h)
            size = (w, h)
        }
        guard let session else { return }
        let options: CFDictionary? = forceKey ? [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary : nil
        forceKey = false
        let hevc = self.hevc
        let sink = onPayload
        let status = VTCompressionSessionEncodeFrame(session, imageBuffer: buffer, presentationTimeStamp: pts,
                                                     duration: .invalid, frameProperties: options,
                                                     infoFlagsOut: nil) { [self] status, _, sample in
            guard status == noErr else { markFailed(); return }
            guard let sample, let payload = Self.payload(sample, hevc: hevc) else { return }
            sink(payload.data, payload.key)
        }
        if status != noErr { invalidate() } // rebuilt, with a keyframe, on the next frame
    }

    private func markFailed() { failed.store(true, ordering: .relaxed) }

    // MARK: Session

    private func makeSession(w: Int, h: Int) -> VTCompressionSession? {
        // Try HEVC with low-latency rate control, then plain HEVC, then the same for H.264.
        for codec in [kCMVideoCodecType_HEVC, kCMVideoCodecType_H264] {
            for lowLatency in [true, false] {
                let spec: CFDictionary? = lowLatency
                    ? [kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true] as CFDictionary : nil
                var s: VTCompressionSession?
                let status = VTCompressionSessionCreate(allocator: nil, width: Int32(w), height: Int32(h), codecType: codec,
                                                        encoderSpecification: spec, imageBufferAttributes: nil,
                                                        compressedDataAllocator: nil, outputCallback: nil, refcon: nil,
                                                        compressionSessionOut: &s)
                guard status == noErr, let s else { continue }
                hevc = codec == kCMVideoCodecType_HEVC
                set(s, kVTCompressionPropertyKey_RealTime, kCFBooleanTrue)
                set(s, kVTCompressionPropertyKey_AllowFrameReordering, kCFBooleanFalse)
                set(s, kVTCompressionPropertyKey_ProfileLevel,
                    hevc ? kVTProfileLevel_HEVC_Main_AutoLevel : kVTProfileLevel_H264_High_AutoLevel)
                set(s, kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality, kCFBooleanTrue)
                set(s, kVTCompressionPropertyKey_ExpectedFrameRate, fps as CFNumber)
                set(s, kVTCompressionPropertyKey_MaxKeyFrameInterval, keyInterval as CFNumber)
                set(s, kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, 2 as CFNumber)
                setBitrate(s)
                VTCompressionSessionPrepareToEncodeFrames(s)
                return s
            }
        }
        return nil
    }

    private func setBitrate(_ s: VTCompressionSession) {
        set(s, kVTCompressionPropertyKey_AverageBitRate, bitrate as CFNumber)
        // Cap one-second bursts at 1.5x so a keyframe can't flood Wi-Fi (ignored where unsupported).
        let limits = [Double(bitrate) * 1.5 / 8, 1.0] as CFArray
        set(s, kVTCompressionPropertyKey_DataRateLimits, limits)
    }

    private func set(_ s: VTCompressionSession, _ key: CFString, _ value: CFTypeRef?) {
        VTSessionSetProperty(s, key: key, value: value)
    }

    // MARK: AVCC → payload

    private static func payload(_ sample: CMSampleBuffer, hevc: Bool) -> (data: Data, key: Bool)? {
        guard let block = CMSampleBufferGetDataBuffer(sample), let desc = CMSampleBufferGetFormatDescription(sample) else {
            return nil
        }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
        let key = !((attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool) ?? false)
        let (sets, nalLength) = parameterSets(desc, hevc: hevc)
        let length = CMBlockBufferGetDataLength(block)
        var avcc = Data(count: length)
        let copied = avcc.withUnsafeMutableBytes {
            CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: length, destination: $0.baseAddress!)
        }
        guard copied == noErr,
              let annexB = try? AnnexB.fromAVCC(avcc, nalLengthSize: nalLength, parameterSets: key ? sets : []) else {
            return nil
        }
        let pts = HostClock.us(CMSampleBufferGetPresentationTimeStamp(sample))
        return (VideoPayload.build(ptsUs: pts, key: key, hevc: hevc, annexB: annexB), key)
    }

    /// VPS/SPS/PPS (HEVC) or SPS/PPS (H.264) and the NAL length-prefix size.
    private static func parameterSets(_ desc: CMFormatDescription, hevc: Bool) -> ([Data], Int) {
        var count = 0
        var nalLength: Int32 = 4
        var sets: [Data] = []
        let get: (Int, UnsafeMutablePointer<UnsafePointer<UInt8>?>?, UnsafeMutablePointer<Int>?,
                  UnsafeMutablePointer<Int>?, UnsafeMutablePointer<Int32>?) -> OSStatus = { i, ptr, size, cnt, nal in
            hevc
                ? CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(desc, parameterSetIndex: i, parameterSetPointerOut: ptr,
                                                                     parameterSetSizeOut: size, parameterSetCountOut: cnt,
                                                                     nalUnitHeaderLengthOut: nal)
                : CMVideoFormatDescriptionGetH264ParameterSetAtIndex(desc, parameterSetIndex: i, parameterSetPointerOut: ptr,
                                                                     parameterSetSizeOut: size, parameterSetCountOut: cnt,
                                                                     nalUnitHeaderLengthOut: nal)
        }
        guard get(0, nil, nil, &count, &nalLength) == noErr else { return ([], 4) }
        for i in 0..<count {
            var ptr: UnsafePointer<UInt8>?
            var size = 0
            if get(i, &ptr, &size, nil, nil) == noErr, let ptr { sets.append(Data(bytes: ptr, count: size)) }
        }
        return (sets, Int(nalLength))
    }
}
