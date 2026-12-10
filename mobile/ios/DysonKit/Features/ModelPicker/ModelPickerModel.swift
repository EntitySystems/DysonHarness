import Foundation
import Observation

/// S6.f model button and S6.h sheet (C24). `supported` is false until `GetSessionModel` succeeds, and again after
/// `model_switch_unsupported` (or an old desktop without the method): the button is then hidden.
@Observable @MainActor
final class ModelPickerModel {
    private(set) var supported = false
    private(set) var current: CurrentModelDto?
    private(set) var models: [ModelOptionDto] = []
    var sheetOpen = false
    private(set) var selectedSlug: String?
    private(set) var selectedEffort: String?
    private(set) var applying = false
    /// `model_apply_failed` line (the last Apply failed).
    private(set) var error = false
    /// The last `load()` failed (other than unsupported): the sheet shows a retry row.
    private(set) var loadFailed = false

    @ObservationIgnored private let sessionId: String
    @ObservationIgnored private let repository: @MainActor () -> RemoteRepository?

    init(sessionId: String, repository: @escaping @MainActor () -> RemoteRepository?) {
        self.sessionId = sessionId
        self.repository = repository
    }

    /// The server's models, plus the current one when it is missing from them.
    var options: [ModelOptionDto] {
        guard let c = current, !models.contains(where: { $0.slug == c.slug }) else { return models }
        return [ModelOptionDto(slug: c.slug, label: c.label, efforts: c.efforts, defaultEffort: c.defaultEffort)] + models
    }

    var selectedOption: ModelOptionDto? { options.first { $0.slug == selectedSlug } }
    /// Efforts of the selected model (empty = no effort control).
    var efforts: [String] { selectedOption?.efforts ?? [] }

    /// Button label: the name before " · " (slug as the fallback) plus " · effort" when one is set.
    var buttonLabel: String? {
        guard let c = current else { return nil }
        let name = c.label.components(separatedBy: " · ").first?.trimmingCharacters(in: .whitespaces) ?? ""
        let base = name.isEmpty ? c.slug : name
        return c.effort.map { "\(base) · \($0)" } ?? base
    }

    /// Loads the state (on every (re)subscribe). An unsupported or old desktop hides the button; other failures keep what is
    /// shown and set `loadFailed`.
    func load() async {
        guard let repo = repository() else { return }
        do {
            apply(try await repo.getSessionModel(sessionId))
            loadFailed = false
        } catch let e as HubError where e.isModelSwitchUnsupported || e.isMissingMethod {
            reset()
        } catch {
            loadFailed = true
        }
    }

    func open() {
        guard supported, let c = current else { return }
        selectedSlug = c.slug
        selectedEffort = c.effort
        error = false
        sheetOpen = true
    }

    func dismiss() { sheetOpen = false; error = false }

    /// Picking another model resets the effort to that model's default (nil when it has none); the current model keeps its effort.
    func select(_ slug: String) {
        guard selectedSlug != slug else { return }
        selectedSlug = slug
        selectedEffort = slug == current?.slug ? current?.effort : options.first { $0.slug == slug }?.defaultEffort
        error = false
    }

    func selectEffort(_ effort: String) { selectedEffort = effort; error = false }

    func applySelection() async {
        guard let slug = selectedSlug, !applying else { return }
        applying = true
        error = false
        defer { applying = false }
        guard let repo = repository() else { error = true; return }
        do {
            let r = try await repo.setSessionModel(sessionId, slug: slug, effort: selectedEffort)
            sheetOpen = false
            apply(r)
        } catch let e as HubError where e.isModelSwitchUnsupported {
            reset()
        } catch {
            self.error = true
        }
    }

    private func apply(_ m: SessionModelDto) {
        supported = true
        current = m.current
        models = m.models
        if !sheetOpen { selectedSlug = m.current.slug; selectedEffort = m.current.effort }
    }

    private func reset() {
        supported = false; current = nil; models = []; sheetOpen = false; selectedSlug = nil; selectedEffort = nil; loadFailed = false
    }
}
