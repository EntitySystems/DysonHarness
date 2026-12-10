# A2UI mobile parity (Android + iOS)

Every desktop A2UI catalog component, kit function and built-in func prefix has a native renderer in the Android app and in the iOS app. Extends [rules_mobile_parity.md](rules_mobile_parity.md). Plan 462.

- Scope: every key of `DysonA2uiCatalog.Components` (101 today), every key of `DysonA2uiCatalog.KitFunctions`, every built-in func prefix of `DysonBuiltInConversationActions` (`open_plan:`, `open_scratch:`, `open_file:`, `open_folder:`, `open_url:`) and every icon name of `A2uiIcons`.
- Android implements all of them. iOS has Layout, Text, Inputs and Overlay (plan 477); the rest may stay `todo` in the PARITY.md "A2UI component matrix" until Part 6 lands (plan 478); it may not be silently absent.
- Adding a component, function, func prefix or icon to the desktop catalog or renderer lands, in the same change:
  - the `mobile/contract-fixtures/v1/a2ui-catalog.json` update;
  - a minimal valid example in `a2ui-component-examples.json` (surface with root id `root`);
  - a row in the `mobile/PARITY.md` "A2UI component matrix" (Android cell non-empty);
  - the Android renderer and its test, or an explicit `partial: <reason>` in the matrix naming the follow-up plan;
  - the contract doc update ([docs/remote/README.md](../docs/remote/README.md)) when the component needs new server data (contract first, per rules_mobile_parity);
  - changed binding, format or chart behaviour: regenerate `a2ui-binding-cases.json` / `a2ui-chart-cases.json` from the C# engine and update the Kotlin port.
- A desktop-only dependency (file system, OS launcher, `gh`, 3D, session roster, hover) gets an explicit mobile fallback, recorded in the matrix "Mobile note". Silent omission is not allowed.
- Security parity: mobile renderers follow the A2UI security rules. No WebView for surfaces; no agent string reaches an `Intent` except through the func router; remote media URLs are never loaded; work-dir bytes only via server media tokens over the pinned client; colours only from tone enums; icons only from the fixed map.
- Guard tests (keep green): in `src/Harness/Harness.Tests/A2uiMobileParityTests.cs`
  - `Catalog_fixture_matches_engine_catalog` (components, functions, func prefixes, icons);
  - `Parity_matrix_has_a_row_per_component`;
  - `Every_example_validates`;
  - `Binding_cases_match_engine`;
  - `Chart_cases_match_engine`.
  Android: `A2uiRegistryTest.registry_covers_catalog_fixture`, `A2uiCatalogSmokeTest`, `ProtocolFixturesTest.everyFixtureFileDecodes`. iOS (`mobile/ios/DysonKitTests/A2ui/`): `A2uiCatalogTests`, `A2uiBindingCasesTests`, `A2uiExamplesSmokeTests` (plan 477; the chart-cases twin lands with plan 478).
- Fixtures are generated from the C# engine once and checked in; never hand-edit expected values.
- Skill: [skills/dyson-a2ui/SKILL.md](../skills/dyson-a2ui/SKILL.md) has a "Mobile" note with the known limits.
