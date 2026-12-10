import Foundation

/// The built-in A2UI icon set (port of `A2uiIcons.cs` / Android `A2uiIcons.kt`) as SF Symbols: the model only ever picks a name,
/// never a drawable. One entry per name in `a2ui-catalog.json` `icons` (36, case-sensitive); unknown names get a plain circle.
nonisolated enum A2uiIcons {
    static let fallback = "circle.fill"

    static let map: [String: String] = [
        "check": "checkmark",
        "x": "xmark",
        "plus": "plus",
        "minus": "minus",
        "arrow-up": "arrow.up",
        "arrow-down": "arrow.down",
        "arrow-left": "arrow.left",
        "arrow-right": "arrow.right",
        "chevron-right": "chevron.right",
        "info": "info.circle.fill",
        "warning": "exclamationmark.triangle.fill",
        "alert-triangle": "exclamationmark.triangle.fill",
        "error": "exclamationmark.circle",
        "alert-circle": "exclamationmark.circle",
        "star": "star.fill",
        "star-half": "star.leadinghalf.filled",
        "clock": "clock",
        "calendar": "calendar",
        "user": "person.fill",
        "file": "doc.text.fill",
        "folder": "folder.fill",
        "link": "link",
        "external-link": "arrow.up.forward.square",
        "search": "magnifyingglass",
        "settings": "gearshape.fill",
        "git-branch": "arrow.triangle.branch",
        "play": "play.fill",
        "pause": "pause.fill",
        // A2UI basic-catalog names onto the set above.
        "arrowBack": "arrow.left",
        "arrowForward": "arrow.right",
        "close": "xmark",
        "add": "plus",
        "remove": "minus",
        "starHalf": "star.leadinghalf.filled",
        "calendarToday": "calendar",
        "person": "person.fill",
    ]

    /// The SF Symbol for `name`, or the generic circle (never nil).
    static func symbol(_ name: String?) -> String { name.flatMap { map[$0] } ?? fallback }

    static func has(_ name: String?) -> Bool { name.map { map[$0] != nil } ?? false }
}
