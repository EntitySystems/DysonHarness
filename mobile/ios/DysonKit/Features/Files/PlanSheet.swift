import SwiftUI

/// Minimal `open_plan:` sheet (`GetPlan`): title, `#id` pill and the markdown body.
/// Placeholder: iOS Part 3 (plan 475) brings the real S10.f plan sheet; once it lands, route `FuncRoute.openPlan` there and
/// delete this file.
struct PlanSheet: View {
    let model: FilesModel

    var body: some View {
        let state = model.plan
        NavigationStack {
            Group {
                switch state?.plan {
                case .ready(let p)?:
                    ScrollView {
                        VStack(alignment: .leading, spacing: 12) {
                            HStack(alignment: .firstTextBaseline, spacing: 8) {
                                Text(verbatim: p.plan.title).font(.title3.weight(.semibold)).accessibilityAddTraits(.isHeader)
                                Text(verbatim: "#\(p.plan.id)")
                                    .font(.caption.weight(.semibold).monospacedDigit())
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 2)
                                    .background(Color(.tertiarySystemFill), in: Capsule())
                            }
                            MarkdownText(text: p.markdown).textSelection(.enabled)
                        }
                        .padding(16)
                    }
                case .failed(let e)?:
                    InlineErrorRow(message: e.text) { model.retryPlan() }
                        .padding(16)
                        .frame(maxHeight: .infinity, alignment: .top)
                default:
                    ProgressView().accessibilityLabel(L("common_loading"))
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .region("S10.f")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { SheetCloseButton(id: "S10.f.close") { model.closePlan() } }
        }
        .presentationDetents([.large])
        .presentationDragIndicator(.visible)
    }
}
