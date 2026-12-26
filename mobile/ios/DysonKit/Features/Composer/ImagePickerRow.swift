import PhotosUI
import SwiftUI

/// S6.f.attach: the photo picker (up to 4 attachments in all). Picks are downscaled off the main actor, then added to the strip.
struct AttachButton: View {
    let composer: ComposerModel
    @State private var picked: [PhotosPickerItem] = []

    var body: some View {
        PhotosPicker(
            selection: $picked, maxSelectionCount: max(1, ImageDownscaler.maxImages - composer.attachments.count), matching: .images
        ) {
            Image(systemName: "plus")
                .font(.body.weight(.semibold))
                .frame(width: 44, height: 44)
        }
        .accessibilityLabel(L("conv_attach"))
        .accessibilityIdentifier("S6.f.attach")
        .onChange(of: picked) { _, items in
            guard !items.isEmpty else { return }
            picked = []
            let first = composer.attachments.count + 1
            Task {
                var datas: [Data] = []
                var unreadable = 0
                for item in items {
                    if let d = try? await item.loadTransferable(type: Data.self) { datas.append(d) } else { unreadable += 1 }
                }
                let inputs = datas
                var batch = await Task.detached { ImageDownscaler.prepare(inputs, firstNumber: first) }.value
                batch.failed += unreadable
                composer.addImages(batch)
            }
        }
    }
}

/// S6.f.thumbs: the attached pictures as 64 pt thumbnails, each with a remove button (48 pt target).
struct AttachmentStrip: View {
    let composer: ComposerModel

    var body: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 12) {
                ForEach(Array(composer.attachments.enumerated()), id: \.element.id) { i, img in
                    ZStack(alignment: .topTrailing) {
                        thumb(img)
                            .frame(width: 64, height: 64)
                            .clipShape(RoundedRectangle(cornerRadius: 10))
                            .accessibilityElement()
                            .accessibilityLabel(L("conv_attach_image", String(i + 1)))
                        Button { composer.removeImage(img.id) } label: {
                            Image(systemName: "xmark.circle.fill")
                                .symbolRenderingMode(.palette)
                                .foregroundStyle(Color.white, Color.black.opacity(0.7))
                                .font(.title3)
                                .frame(width: 48, height: 48)
                                .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .offset(x: 16, y: -16)
                        .accessibilityLabel(L("conv_attach_remove", String(i + 1)))
                        .accessibilityIdentifier("S6.f.remove")
                    }
                    .padding(.top, 12)
                    .padding(.trailing, 12)
                }
            }
            .padding(.horizontal, 4)
        }
        .region("S6.f.thumbs")
    }

    @ViewBuilder private func thumb(_ img: PreparedImage) -> some View {
        if let data = img.thumbJPEG, let ui = UIImage(data: data) {
            Image(uiImage: ui).resizable().scaledToFill()
        } else {
            Color(.tertiarySystemFill)
        }
    }
}
