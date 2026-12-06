import AVFoundation
import VideoToolbox

/// H.264 Annex-B access units → VideoToolbox (async, real-time) → AVSampleBufferDisplayLayer, shown immediately.
final class VideoDecoder {
    private weak var layer: AVSampleBufferDisplayLayer?
    private var session: VTDecompressionSession?
    private var format: CMVideoFormatDescription?
    private var sps: Data?
    private var pps: Data?
    private var lastKeyframeRequest = Date.distantPast
    private let lock = NSLock()   // decode() runs on the network queue, reset() on the main thread

    var onFrameShown: (() -> Void)?
    var onNeedKeyframe: (() -> Void)?

    init(layer: AVSampleBufferDisplayLayer) { self.layer = layer }

    func reset() {
        lock.lock(); defer { lock.unlock() }
        if let s = session { VTDecompressionSessionInvalidate(s) }
        session = nil; format = nil; sps = nil; pps = nil
        layer?.flushAndRemoveImage()
    }

    func decode(_ annexB: Data) {
        lock.lock(); defer { lock.unlock() }
        var vcl: [Data] = []
        var newParams = false
        for nal in VideoDecoder.nalUnits(in: annexB) where !nal.isEmpty {
            switch nal[nal.startIndex] & 0x1F {
            case 7: if sps != nal { sps = nal; newParams = true }
            case 8: if pps != nal { pps = nal; newParams = true }
            case 1, 5: vcl.append(nal)
            default: break
            }
        }
        if newParams || (session == nil && sps != nil && pps != nil) { rebuildSession() }
        guard let session = session, let format = format else {
            if !vcl.isEmpty { requestKeyframe() }
            return
        }
        guard !vcl.isEmpty else { return }

        // Annex-B → AVCC (4-byte big-endian length prefixes)
        var avcc = Data(capacity: annexB.count + 16)
        for nal in vcl {
            var len = UInt32(nal.count).bigEndian
            withUnsafeBytes(of: &len) { avcc.append(contentsOf: $0) }
            avcc.append(nal)
        }
        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(allocator: nil, memoryBlock: nil, blockLength: avcc.count,
                                                 blockAllocator: nil, customBlockSource: nil, offsetToData: 0,
                                                 dataLength: avcc.count, flags: 0, blockBufferOut: &block) == noErr,
              let blockBuffer = block else { return }
        let copied = avcc.withUnsafeBytes {
            CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: blockBuffer,
                                          offsetIntoDestination: 0, dataLength: avcc.count)
        }
        guard copied == noErr else { return }

        var sample: CMSampleBuffer?
        var size = avcc.count
        guard CMSampleBufferCreateReady(allocator: nil, dataBuffer: blockBuffer, formatDescription: format,
                                        sampleCount: 1, sampleTimingEntryCount: 0, sampleTimingArray: nil,
                                        sampleSizeEntryCount: 1, sampleSizeArray: &size,
                                        sampleBufferOut: &sample) == noErr,
              let sampleBuffer = sample else { return }

        let status = VTDecompressionSessionDecodeFrame(
            session, sampleBuffer: sampleBuffer,
            flags: [._EnableAsynchronousDecompression, ._1xRealTimePlayback],
            infoFlagsOut: nil
        ) { [weak self] status, _, imageBuffer, _, _ in
            guard let self = self else { return }
            guard status == noErr, let imageBuffer = imageBuffer else { self.requestKeyframe(); return }
            self.show(imageBuffer)
        }
        if status != noErr { requestKeyframe() }
    }

    private func rebuildSession() {
        if let s = session { VTDecompressionSessionInvalidate(s) }
        session = nil; format = nil
        guard let sps = sps, let pps = pps else { return }

        var fmt: CMVideoFormatDescription?
        let st: OSStatus = sps.withUnsafeBytes { spsRaw in
            pps.withUnsafeBytes { ppsRaw in
                var pointers: [UnsafePointer<UInt8>] = [
                    spsRaw.bindMemory(to: UInt8.self).baseAddress!,
                    ppsRaw.bindMemory(to: UInt8.self).baseAddress!,
                ]
                var sizes: [Int] = [sps.count, pps.count]
                return CMVideoFormatDescriptionCreateFromH264ParameterSets(
                    allocator: nil, parameterSetCount: 2, parameterSetPointers: &pointers,
                    parameterSetSizes: &sizes, nalUnitHeaderLength: 4, formatDescriptionOut: &fmt)
            }
        }
        guard st == noErr, let fmt = fmt else { return }

        let attrs: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
            kCVPixelBufferMetalCompatibilityKey: true,
            kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any],
        ]
        var s: VTDecompressionSession?
        guard VTDecompressionSessionCreate(allocator: nil, formatDescription: fmt, decoderSpecification: nil,
                                           imageBufferAttributes: attrs as CFDictionary, outputCallback: nil,
                                           decompressionSessionOut: &s) == noErr, let s = s else { return }
        VTSessionSetProperty(s, key: kVTDecompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        format = fmt
        session = s
    }

    private func show(_ image: CVImageBuffer) {
        // The PC converts with BT.709; say so explicitly instead of relying on the SPS.
        CVBufferSetAttachment(image, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(image, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)

        var fd: CMVideoFormatDescription?
        guard CMVideoFormatDescriptionCreateForImageBuffer(allocator: nil, imageBuffer: image, formatDescriptionOut: &fd) == noErr,
              let formatDesc = fd else { return }
        var timing = CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: .zero, decodeTimeStamp: .invalid)
        var sample: CMSampleBuffer?
        guard CMSampleBufferCreateReadyWithImageBuffer(allocator: nil, imageBuffer: image, formatDescription: formatDesc,
                                                       sampleTiming: &timing, sampleBufferOut: &sample) == noErr,
              let sampleBuffer = sample else { return }
        if let arr = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: true),
           CFArrayGetCount(arr) > 0 {
            let dict = unsafeBitCast(CFArrayGetValueAtIndex(arr, 0), to: CFMutableDictionary.self)
            CFDictionarySetValue(dict, Unmanaged.passUnretained(kCMSampleAttachmentKey_DisplayImmediately).toOpaque(),
                                 Unmanaged.passUnretained(kCFBooleanTrue).toOpaque())
        }
        guard let layer = layer else { return }
        if layer.status == .failed { layer.flush() }
        layer.enqueue(sampleBuffer)
        onFrameShown?()
    }

    private func requestKeyframe() {
        let now = Date()
        guard now.timeIntervalSince(lastKeyframeRequest) > 0.5 else { return }
        lastKeyframeRequest = now
        onNeedKeyframe?()
    }

    /// Splits an Annex-B byte stream into NAL units (start codes removed).
    static func nalUnits(in data: Data) -> [Data] {
        let b = [UInt8](data)
        var result: [Data] = []
        var start = -1
        var i = 0
        let n = b.count
        while i + 2 < n {
            if b[i] == 0 && b[i + 1] == 0 && b[i + 2] == 1 {
                if start >= 0 {
                    var end = i
                    while end > start && b[end - 1] == 0 { end -= 1 }
                    result.append(Data(b[start ..< end]))
                }
                start = i + 3
                i += 3
            } else {
                i += 1
            }
        }
        if start >= 0 && start < n { result.append(Data(b[start ..< n])) }
        return result
    }
}
