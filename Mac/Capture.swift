import AppKit
import AVFoundation
import ScreenCaptureKit
import VideoToolbox

typealias Packet = @convention(c) (Int32, Int32, UnsafeRawPointer, Int32) -> Void

// The managed side copies each packet before the callback returns. A session
// ID prevents a late encoder callback from refilling a cleared buffer.
struct Sink {
    let id: Int32
    let write: Packet

    func send(_ kind: Int32, _ data: Data) {
        data.withUnsafeBytes { if let bytes = $0.baseAddress { write(id, kind, bytes, Int32($0.count)) } }
    }

    func fail(_ message: String) { send(4, Data(message.utf8)) }
}

final class ScreenEncoder {
    private let session: VTCompressionSession
    private let sink: Sink
    private var frame: Int64 = 0

    init(width: Int, height: Int, sink: Sink) throws {
        self.sink = sink
        var encoder: VTCompressionSession?
        let spec = [kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: true] as CFDictionary
        let result = VTCompressionSessionCreate(allocator: nil, width: Int32(width), height: Int32(height),
            codecType: kCMVideoCodecType_H264, encoderSpecification: spec, imageBufferAttributes: nil,
            compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &encoder)
        guard result == noErr, let encoder else { throw NSError(domain: NSOSStatusErrorDomain, code: Int(result)) }
        session = encoder
        let properties: [CFString: Any] = [
            kVTCompressionPropertyKey_RealTime: true,
            kVTCompressionPropertyKey_AllowFrameReordering: false,
            kVTCompressionPropertyKey_MaxKeyFrameInterval: 30,
            kVTCompressionPropertyKey_ExpectedFrameRate: 30,
            kVTCompressionPropertyKey_AverageBitRate: 4_000_000,
            kVTCompressionPropertyKey_ProfileLevel: kVTProfileLevel_H264_Main_AutoLevel,
        ]
        let status = VTSessionSetProperties(encoder, propertyDictionary: properties as CFDictionary)
        if status != noErr { throw NSError(domain: NSOSStatusErrorDomain, code: Int(status)) }
    }

    func encode(_ image: CVPixelBuffer) {
        let time = CMTime(value: frame, timescale: 30)
        frame += 1
        let result = VTCompressionSessionEncodeFrame(session, imageBuffer: image, presentationTimeStamp: time,
            duration: CMTime(value: 1, timescale: 30), frameProperties: nil, infoFlagsOut: nil) { [sink] status, _, sample in
            guard status == noErr, let sample, let packet = Self.annexB(sample) else {
                sink.fail("The Mac video encoder stopped. Resume replay to try again.")
                return
            }
            sink.send(packet.keyframe ? 1 : 0, packet.bytes)
        }
        if result != noErr { sink.fail("Could not encode the screen. Resume replay to try again.") }
    }

    func finish() { VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid) }
    deinit { VTCompressionSessionInvalidate(session) }

    // VideoToolbox supplies length-prefixed NALs and keeps decoder configuration
    // in the format description. A replay can begin at *any* sync picture.
    private static func annexB(_ sample: CMSampleBuffer) -> (bytes: Data, keyframe: Bool)? {
        guard let block = sample.dataBuffer, let format = sample.formatDescription else { return nil }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString: Any]]
        let keyframe = attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool != true
        var data = Data(capacity: block.dataLength + 128)
        if keyframe {
            var count = 0, header: Int32 = 0
            guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: 0,
                parameterSetPointerOut: nil, parameterSetSizeOut: nil, parameterSetCountOut: &count,
                nalUnitHeaderLengthOut: &header) == noErr, header == 4 else { return nil }
            for index in 0..<count {
                var bytes: UnsafePointer<UInt8>?, size = 0
                guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex: index,
                    parameterSetPointerOut: &bytes, parameterSetSizeOut: &size, parameterSetCountOut: nil,
                    nalUnitHeaderLengthOut: nil) == noErr, let bytes else { return nil }
                data.append(contentsOf: [0, 0, 0, 1])
                data.append(bytes, count: size)
            }
        }
        let prefix = data.count
        data.count += block.dataLength
        let valid = data.withUnsafeMutableBytes { (bytes: UnsafeMutableRawBufferPointer) -> Bool in
            guard let base = bytes.baseAddress,
                  CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: block.dataLength, destination: base + prefix) == noErr else { return false }
            var offset = prefix
            while offset + 4 <= bytes.count {
                let size = Int(UInt32(bigEndian: bytes.loadUnaligned(fromByteOffset: offset, as: UInt32.self)))
                bytes.storeBytes(of: UInt32(1).bigEndian, toByteOffset: offset, as: UInt32.self)
                offset += 4 + size
            }
            return offset == bytes.count
        }
        return valid ? (data, keyframe) : nil
    }
}

private final class AudioSource {
    private let output: AVAudioFormat
    private var converter: AVAudioConverter?

    init(channels: UInt32) {
        output = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 48000, channels: channels, interleaved: true)!
    }

    func convert(_ sample: CMSampleBuffer, sink: Sink, kind: Int32) {
        guard let description = sample.formatDescription, let asbd = CMAudioFormatDescriptionGetStreamBasicDescription(description),
              let format = AVAudioFormat(streamDescription: asbd), sample.numSamples > 0,
              let input = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(sample.numSamples)) else { return }
        input.frameLength = input.frameCapacity
        if converter?.inputFormat != format { converter = AVAudioConverter(from: format, to: output) }
        let capacity = AVAudioFrameCount(ceil(Double(input.frameLength) * output.sampleRate / format.sampleRate)) + 32
        guard let converter, let result = AVAudioPCMBuffer(pcmFormat: output, frameCapacity: capacity),
              CMSampleBufferCopyPCMDataIntoAudioBufferList(sample, at: 0, frameCount: Int32(sample.numSamples),
                  into: input.mutableAudioBufferList) == noErr else { sink.fail("Could not read the selected audio input."); return }
        var pending: AVAudioPCMBuffer? = input
        let status = converter.convert(to: result, error: nil) { _, state in
            guard let next = pending else { state.pointee = .noDataNow; return nil }
            pending = nil
            state.pointee = .haveData
            return next
        }
        if status == .error { sink.fail("Could not convert the selected audio input."); return }
        let block = result.audioBufferList.pointee.mBuffers
        if block.mDataByteSize > 0, let bytes = block.mData { sink.write(sink.id, kind, bytes, Int32(block.mDataByteSize)) }
    }
}

final class Capture: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    private let queue = DispatchQueue(label: "app.reelback.frames", qos: .userInitiated)
    private let sink: Sink
    private lazy var sound = AudioSource(channels: 2)
    private lazy var microphone = AudioSource(channels: 1)
    private var encoder: ScreenEncoder?
    private var latest: CVPixelBuffer?
    private var timer: DispatchSourceTimer?
    @MainActor private var stream: SCStream?
    @MainActor private var stopped = false
    @MainActor private static var requested = false

    init(sink: Sink) { self.sink = sink }

    // Never read window titles. Watch lists use the largest window per app;
    // current-window mode uses front-to-back order on the active Space.
    @MainActor static func applications(current previous: String? = nil) -> String {
        struct App: Encodable {
            let name: String, pid: pid_t, window: CGWindowID, executable: String?
        }
        let front = NSWorkspace.shared.frontmostApplication?.processIdentifier
        // Bringing the library forward can move us off a full-screen app's Space.
        let options: CGWindowListOption = previous == nil || front == getpid() ? .optionAll : .optionOnScreenOnly
        let windows = CGWindowListCopyWindowInfo([options, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] ?? []
        var largest = [pid_t: (id: CGWindowID, area: Double)]()
        for window in windows {
            guard window[kCGWindowLayer as String] as? Int == 0,
                  let pid = window[kCGWindowOwnerPID as String] as? pid_t,
                  let id = window[kCGWindowNumber as String] as? CGWindowID,
                  let bounds = window[kCGWindowBounds as String] as? [String: Double],
                  let width = bounds["Width"], let height = bounds["Height"], width >= 64, height >= 64 else { continue }
            if let previous {
                // While our own library is in front, keep only the exact
                // window that was already being captured, if still present.
                guard front == getpid() ? previous == "\(pid):\(id)" : pid == front,
                      pid != getpid(), let name = NSRunningApplication(processIdentifier: pid)?.localizedName,
                      let data = try? JSONEncoder().encode(App(name: name, pid: pid, window: id, executable: nil)) else { continue }
                return String(decoding: data, as: UTF8.self)
            }
            let area = width * height
            if let previous = largest[pid], previous.area > area || previous.area == area && previous.id < id { continue }
            largest[pid] = (id, area)
        }
        if previous != nil { return "null" }
        let apps = NSWorkspace.shared.runningApplications.compactMap { running -> App? in
            let pid = running.processIdentifier
            guard pid != getpid(), pid > 0, !running.isTerminated,
                  running.activationPolicy == .regular || largest[pid] != nil,
                  let name = running.localizedName, !name.isEmpty else { return nil }
            return App(name: name, pid: pid, window: largest[pid]?.id ?? 0, executable: running.executableURL?.lastPathComponent)
        }
        guard let data = try? JSONEncoder().encode(apps) else { return "[]" }
        return String(decoding: data, as: UTF8.self)
    }

    @MainActor func start(kind: Int32, pid: pid_t, window: CGWindowID) async {
        guard !stopped else { return }
        if !CGPreflightScreenCaptureAccess() && !Self.requested {
            Self.requested = true
            CGRequestScreenCaptureAccess()
        }
        guard CGPreflightScreenCaptureAccess() else {
            sink.fail("Allow Rewind Cat in System Settings → Privacy & Security → Screen & System Audio Recording, then reopen the app.")
            return
        }
        let video = kind == 0, audio = kind == 1, mic = kind == 2
        if mic, !(await AVCaptureDevice.requestAccess(for: .audio)) {
            sink.fail("Allow Microphone in Privacy & Security, or turn it off in Rewind Cat settings.")
            return
        }
        do {
            let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: false)
            guard !stopped else { return }
            guard let screen = content.displays.first(where: { $0.displayID == CGMainDisplayID() }) else {
                sink.fail("No main display is available. Reconnect the display and resume replay."); return
            }
            let filter: SCContentFilter
            if pid == 0 {
                filter = SCContentFilter(display: screen, excludingWindows: [])
            } else if video {
                guard let target = content.windows.first(where: { $0.windowID == window && $0.owningApplication?.processID == pid }) else {
                    sink.fail("The selected app window is no longer available."); return
                }
                filter = SCContentFilter(desktopIndependentWindow: target)
            } else {
                guard let target = content.applications.first(where: { $0.processID == pid }) else {
                    sink.fail("The selected app audio is no longer available."); return
                }
                filter = SCContentFilter(display: screen, including: [target], exceptingWindows: [])
            }
            let pixels = Double(filter.pointPixelScale)
            let width = filter.contentRect.width * pixels, height = filter.contentRect.height * pixels
            let scale = min(1, 1920 / width, 1080 / height)
            let settings = SCStreamConfiguration()
            // Audio-only streams have no screen output or video encoder.
            settings.width = video ? max(2, Int(width * scale) & ~1) : 16
            settings.height = video ? max(2, Int(height * scale) & ~1) : 16
            settings.minimumFrameInterval = CMTime(value: 1, timescale: video ? 30 : 1)
            settings.ignoreShadowsSingleWindow = true
            settings.preservesAspectRatio = true
            settings.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
            settings.queueDepth = 3
            settings.showsCursor = video
            settings.capturesAudio = audio
            settings.excludesCurrentProcessAudio = true
            settings.sampleRate = 48000
            settings.channelCount = 2
            settings.captureMicrophone = mic
            let encoder = video ? try ScreenEncoder(width: settings.width, height: settings.height, sink: sink) : nil
            let stream = SCStream(filter: filter, configuration: settings, delegate: self)
            try stream.addStreamOutput(self, type: video ? .screen : mic ? .microphone : .audio, sampleHandlerQueue: queue)
            self.stream = stream
            try await stream.startCapture()
            guard !stopped else { try? await stream.stopCapture(); return }
            guard let encoder else { return }
            // ScreenCaptureKit may emit no frames on a still desktop. Keep one
            // surface and feed the encoder at a constant cadence for A/V sync.
            queue.sync {
                self.encoder = encoder
                let clock = DispatchSource.makeTimerSource(queue: self.queue)
                clock.schedule(deadline: .now(), repeating: .nanoseconds(1_000_000_000 / 30), leeway: .milliseconds(2))
                clock.setEventHandler { [weak self] in
                    guard let self, let image = self.latest else { return }
                    self.encoder?.encode(image)
                }
                self.timer = clock
                clock.resume()
            }
        } catch { sink.fail("Screen capture stopped. \(error.localizedDescription)") }
    }

    @MainActor func stop() {
        stopped = true
        stream?.stopCapture(completionHandler: nil)
        stream = nil
        queue.async {
            self.timer?.cancel()
            self.timer = nil
            self.encoder = nil
            self.latest = nil
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) { sink.fail(error.localizedDescription) }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard sample.isValid else { return }
        switch type {
        case .screen:
            guard let meta = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
                  let raw = meta.first?[.status] as? Int, SCFrameStatus(rawValue: raw) == .complete else { return }
            latest = sample.imageBuffer
        case .audio: sound.convert(sample, sink: sink, kind: 2)
        case .microphone: microphone.convert(sample, sink: sink, kind: 3)
        @unknown default: break
        }
    }
}
