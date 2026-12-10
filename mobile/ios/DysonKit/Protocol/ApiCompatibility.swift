import Foundation

nonisolated enum ContractCheck: Equatable, Sendable {
    case compatible, updateApp, updateDesktop
}

/// Version gate (C14): a different major is refused. A missing or unparseable server api counts as an older desktop.
nonisolated enum ApiCompatibility {
    static func check(serverApi: Int?, appMajor: Int = Contract.apiMajor) -> ContractCheck {
        guard let serverApi else { return .updateDesktop }
        if serverApi > appMajor { return .updateApp }
        if serverApi < appMajor { return .updateDesktop }
        return .compatible
    }
}
