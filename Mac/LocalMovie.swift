import WebKit

// WKWebView can read the packaged page, not the user's Downloads directory.
// Give the player temporary range access to its selected sources. An edit
// can use two pictures and multiple independent sound tracks at once.
@MainActor final class LocalMovie: NSObject, WKURLSchemeHandler {
    private var files: [URL: URL] = [:]
    private var reads: [ObjectIdentifier: Task<Void, Never>] = [:]

    func open(_ file: URL) -> URL {
        let ext = file.pathExtension.lowercased() == "m4a" ? "m4a" : "mp4"
        let url = URL(string: "reelback://clip/\(UUID().uuidString).\(ext)")!
        files[url] = file
        return url
    }

    func clear() { files.removeAll() }

    func webView(_ webView: WKWebView, start task: WKURLSchemeTask) {
        guard let url = task.request.url, let file = files[url] else { task.didFailWithError(URLError(.fileDoesNotExist)); return }
        let id = ObjectIdentifier(task)
        reads[id] = Task {
            defer { reads[id] = nil }
            do {
                let handle = try FileHandle(forReadingFrom: file)
                defer { try? handle.close() }
                let size = try handle.seekToEnd()
                guard size > 0 else { throw URLError(.zeroByteResource) }
                var first: UInt64 = 0, last = size - 1
                let range = task.request.value(forHTTPHeaderField: "Range")
                if let range, range.hasPrefix("bytes=") {
                    let bounds = range.dropFirst(6).split(separator: "-", omittingEmptySubsequences: false)
                    if bounds.count == 2 {
                        first = UInt64(bounds[0]) ?? 0
                        last = min(last, UInt64(bounds[1]) ?? last)
                    }
                }
                guard first <= last else { throw URLError(.badServerResponse) }
                try handle.seek(toOffset: first)
                var remaining = last - first + 1
                let mime = url.pathExtension == "m4a" ? "audio/mp4" : "video/mp4"
                var headers = ["Content-Type": mime, "Accept-Ranges": "bytes", "Content-Length": String(remaining)]
                if range != nil { headers["Content-Range"] = "bytes \(first)-\(last)/\(size)" }
                task.didReceive(HTTPURLResponse(url: url, statusCode: range == nil ? 200 : 206, httpVersion: "HTTP/1.1", headerFields: headers)!)
                while remaining > 0 && task.request.httpMethod != "HEAD" {
                    try Task.checkCancellation()
                    guard let part = try handle.read(upToCount: Int(min(remaining, 256 * 1024))), !part.isEmpty else { throw URLError(.cannotDecodeContentData) }
                    task.didReceive(part)
                    remaining -= UInt64(part.count)
                    await Task.yield()
                }
                if !Task.isCancelled { task.didFinish() }
            } catch { if !Task.isCancelled { task.didFailWithError(error) } }
        }
    }

    func webView(_ webView: WKWebView, stop task: WKURLSchemeTask) {
        reads.removeValue(forKey: ObjectIdentifier(task))?.cancel()
    }
}
