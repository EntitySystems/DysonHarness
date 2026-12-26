import DysonKit
import SwiftUI
import UIKit

/// Share extension principal class (S14): hosts DysonKit's SwiftUI `ShareView` and ends the extension request on Close or Done.
/// A share extension cannot open its app, so the Sent screen tells the user to open Dyson Remote instead.
final class ShareViewController: UIViewController {
    /// The share's own temp folder; `ShareModel` deletes it on Close and after a send.
    private let workDir = FileManager.default.temporaryDirectory.appendingPathComponent("share-\(UUID().uuidString)", isDirectory: true)

    override func viewDidLoad() {
        super.viewDidLoad()
        let items = extensionContext?.inputItems.compactMap { $0 as? NSExtensionItem } ?? []
        let root = ShareView(extensionItems: items, workDir: workDir, close: { [weak self] in self?.finish() })
        let host = UIHostingController(rootView: root)
        addChild(host)
        host.view.frame = view.bounds
        host.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        view.addSubview(host.view)
        host.didMove(toParent: self)
    }

    private func finish() {
        try? FileManager.default.removeItem(at: workDir)
        extensionContext?.completeRequest(returningItems: nil)
    }
}
