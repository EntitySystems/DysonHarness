import DysonKit
import SwiftUI
import UIKit

/// Share extension principal class (S14): hosts DysonKit's SwiftUI `ShareView` and ends the extension request on Close or
/// after "Open Dyson".
final class ShareViewController: UIViewController {
    /// The share's own temp folder; `ShareModel` deletes it on Close and after a send.
    private let workDir = FileManager.default.temporaryDirectory.appendingPathComponent("share-\(UUID().uuidString)", isDirectory: true)

    override func viewDidLoad() {
        super.viewDidLoad()
        let items = extensionContext?.inputItems.compactMap { $0 as? NSExtensionItem } ?? []
        let root = ShareView(
            extensionItems: items, workDir: workDir,
            open: { [weak self] url in self?.openApp(url) },
            close: { [weak self] in self?.finish() })
        let host = UIHostingController(rootView: root)
        addChild(host)
        host.view.frame = view.bounds
        host.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        view.addSubview(host.view)
        host.didMove(toParent: self)
    }

    /// `NSExtensionContext.open` is documented for Today widgets; a share extension usually gets `false`. No private API and no
    /// responder-chain `UIApplication` hack: when the system refuses, the share just closes (the prompt is already sent).
    private func openApp(_ url: URL) {
        guard let context = extensionContext else { return }
        context.open(url) { [weak self] _ in
            Task { @MainActor in self?.finish() }
        }
    }

    private func finish() {
        try? FileManager.default.removeItem(at: workDir)
        extensionContext?.completeRequest(returningItems: nil)
    }
}
