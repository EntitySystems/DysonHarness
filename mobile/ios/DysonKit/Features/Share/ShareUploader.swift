import Foundation

/// Uploads one file for the selected host (C33). Tests pass a scripted closure; `ShareUploader.live` the pinned `HttpClient`.
typealias ShareUpload = @Sendable (_ file: URL, _ fileName: String) async -> ApiResult<UploadDto>

enum ShareUploader {
    /// `POST /api/remote/uploads` through the host's pinned client, streamed from disk. The token is read per call from the
    /// shared Keychain group; a missing token is a 401.
    static func live(host: KnownHost, tokens: TokenStore) -> ShareUpload {
        let http = HttpClient(endpoint: host.endpoint)
        let hostId = host.id
        return { file, name in
            guard let token = tokens.load(hostId: hostId)?.token else { return .unauthorized(problem: nil) }
            return await http.upload(fileURL: file, fileName: name, token: token)
        }
    }

    /// Uploads, in list order, every item that has no `uploadId` yet. `progress(i, n)` runs before item `i` of `n` goes up and
    /// `uploaded` after each success. Returns nil when every item is uploaded, else the first failure (later files are not tried).
    /// ponytail: progress is per file; byte progress needs a URLSession task delegate.
    static func uploadAll(
        _ items: [ShareItem], upload: ShareUpload,
        progress: (_ index: Int, _ count: Int) -> Void,
        uploaded: (_ itemId: String, _ uploadId: String) -> Void
    ) async -> ApiResult<UploadDto>? {
        for (i, item) in items.enumerated() where item.uploadId == nil {
            guard let file = item.file else { return .serverError } // an item with an issue never gets here (Send is disabled)
            progress(i, items.count)
            let r = await upload(file, item.name)
            guard case .ok(let dto) = r else { return r }
            uploaded(item.id, dto.uploadId)
        }
        return nil
    }
}
