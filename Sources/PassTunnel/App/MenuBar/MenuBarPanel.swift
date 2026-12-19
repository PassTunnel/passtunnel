import AppKit
import Carbon.HIToolbox
import PassTunnelCore
import PassTunnelKit
import SwiftUI

// The menu bar (decision D-23): the badges of the profiles that are connecting, connected or dropped (the shield while
// there are none), and a panel with one switch per pinned or active profile, the copy items and the app items
// (docs/APP.md, Menu bar). The status item is `MenuBarLabel`.

extension AppModel {
    /// Profiles whose connection is up (with or without a problem).
    var connectedCount: Int { profiles.filter { state($0.id).isConnected }.count }

    /// The profile the panel's copy items are for (`CopyTarget`): the default profile, else the one that sent a code
    /// last, else the first with a code.
    var copyTarget: Profile? {
        CopyTarget.profile(
            in: profiles, defaultID: prefs.defaultProfile, hasCode: { hasCode($0) },
            lastCodeSent: { previewStates == nil ? connections.lastCodeSent($0) : nil })
    }
}

/// What the panel does with a profile's code.
private enum PanelAction: Hashable {
    case copyCode, copyPasswordAndCode, copyUsername, copyPassword, typeCode

    /// The shortcut, shown beside the copy target's actions.
    var shortcut: String? {
        switch self {
        case .copyCode: return "⌘C"
        case .copyPasswordAndCode: return "⇧⌘C"
        case .copyUsername, .copyPassword, .typeCode: return nil
        }
    }

    /// The title under a profile's name, which says whose code it is.
    var title: String {
        switch self {
        case .copyUsername: return String(localized: "User name")
        case .copyPassword: return String(localized: "Password")
        case .copyCode: return String(localized: "Copy code")
        case .copyPasswordAndCode: return String(localized: "Copy password + code")
        case .typeCode: return String(localized: "Type code")
        }
    }

    /// The title after an account's "Copy" ("User name", "Password", "Code"), which keeps its row to one line.
    var accountTitle: String {
        self == .copyCode ? String(localized: "Code") : title
    }

    /// Copies something (as opposed to typing the code).
    var copies: Bool { self != .typeCode }

    /// The title with the profile's name: for VoiceOver and the tooltip.
    func label(_ name: String) -> String {
        switch self {
        case .copyUsername: return String(localized: "Copy user name for \(name)")
        case .copyPassword: return String(localized: "Copy password for \(name)")
        case .copyCode: return String(localized: "Copy code for \(name)")
        case .copyPasswordAndCode: return String(localized: "Copy password and code for \(name)")
        case .typeCode: return String(localized: "Type code for \(name)")
        }
    }

    var identifier: String {
        switch self {
        case .copyUsername: return "copyUsername"
        case .copyPassword: return "copyPassword"
        case .copyCode: return "copyCode"
        case .copyPasswordAndCode: return "copyPasswordCode"
        case .typeCode: return "typeCode"
        }
    }
}

/// What can be focused and used in the panel, in the order the arrow keys go through it.
private enum PanelItem: Hashable {
    case profile(String)
    /// An action under a profile's row.
    case action(PanelAction, String)
    /// A keyboard shortcut for an action on the current copy target.
    case targetAction(PanelAction)
    case add, open, settings, quit

    /// The shortcut shown beside the item.
    var shortcut: String? {
        switch self {
        case .settings: return "⌘,"
        case .quit: return "⌘Q"
        default: return nil
        }
    }

    /// For UI automation (docs/APP.md, Accessibility).
    var identifier: String {
        switch self {
        case .profile(let id): return "menu.\(id).toggle"
        case .action(let action, let id): return "menu.\(id).\(action.identifier)"
        case .targetAction(let action): return "menu.\(action.identifier)"
        case .add: return "menu.add"
        case .open: return "menu.open"
        case .settings: return "menu.settings"
        case .quit: return "menu.quit"
        }
    }
}

/// The 330 pt panel under the status item, with switches for VPNs and copy actions for
/// connected VPNs and the copy target. More than four profiles scroll.
struct MenuBarPanel: View {
    @EnvironmentObject private var model: AppModel
    /// Pins the time and leaves out the keyboard handling (renders).
    var now: Date?

    @FocusState private var focus: PanelItem?
    @State private var hovered: PanelItem?
    @State private var window = PanelWindow()
    /// The profiles listed since the panel opened: one switched off here stays in the list until the panel closes.
    @State private var listed: Set<String> = []

    /// Rows shown before the list scrolls, and their minimum height.
    static let visibleRows = 4
    static let rowHeight: CGFloat = 44

    /// Keep the copy target visible even when it is idle and unpinned.
    private func profiles(including target: Profile?) -> [Profile] {
        var ids = Set(model.panelProfiles.map(\.id))
        if now == nil { ids.formUnion(listed) }
        if let target { ids.insert(target.id) }
        return model.profiles.filter { ids.contains($0.id) }
    }

    var body: some View {
        let target = model.copyTarget
        let profiles = profiles(including: target)
        VStack(alignment: .leading, spacing: 0) {
            header
            if profiles.isEmpty {
                Text(String(localized: "No VPN profiles yet"))
                    .typography(.body)
                    .foregroundStyle(Palette.fg2)
                    .padding(.horizontal, 10)
                    .frame(minHeight: 30)
                item(.add, String(localized: "Add a VPN…"))
            } else {
                rows(profiles, target: target)
            }
            separator
            item(.open, String(localized: "Open PassTunnel"))
            item(.settings, String(localized: "Settings…"), shortcut: PanelItem.settings.shortcut)
            item(.quit, String(localized: "Quit"), shortcut: PanelItem.quit.shortcut)
        }
        .padding(6)
        .frame(width: 330)
        .background {
            if now == nil { PanelKeys(window: window, handle: handle) }
        }
        .onAppear {
            if now == nil { listed = Set(model.panelProfiles.map(\.id)) }
        }
        .onChange(of: model.panelProfiles.map(\.id)) { ids in
            if now == nil { listed.formUnion(ids) }
        }
        .onDisappear {
            guard now == nil else { return }
            focus = nil
            hovered = nil
            listed = []
            // The rows showed the drop; the dot on the badge goes with it.
            model.markDropsSeen()
        }
    }

    /// The status item's VoiceOver label: "PassTunnel, 2 connected", and the drop the dot stands for.
    static func statusItemLabel(_ model: AppModel) -> String {
        let connected = model.connectedCount
        let label =
            connected == 0
            ? String(localized: "PassTunnel, not connected")
            : String(localized: "PassTunnel, \(connected) connected")
        return model.droppedUnseen.isEmpty ? label : String(localized: "\(label), a connection dropped")
    }

    // MARK: parts

    private var header: some View {
        let connected = model.connectedCount
        let title = connected == 0 ? "PassTunnel" : String(localized: "PassTunnel · \(connected) connected")
        return Text(title)
            .typography(.buttonSmall)
            .foregroundStyle(Palette.fg2)
            .padding(.horizontal, 10)
            .frame(maxWidth: .infinity, minHeight: 30, alignment: .leading)
            .accessibilityAddTraits(.isHeader)
    }

    private var separator: some View {
        Rectangle()
            .fill(Palette.line)
            .frame(height: Elevation.hairline)
            .padding(.vertical, 5)
            .padding(.horizontal, 10)
            .accessibilityHidden(true)
    }

    @ViewBuilder
    private func rows(_ profiles: [Profile], target: Profile?) -> some View {
        let list = VStack(spacing: 0) {
            ForEach(profiles) { p in
                VStack(alignment: .leading, spacing: 0) {
                    row(p)
                    let actions = shownActions(p, target: target)
                    if !actions.isEmpty { actionBar(p, actions, isTarget: p.id == target?.id) }
                }
            }
        }
        if profiles.count > Self.visibleRows {
            ScrollViewReader { proxy in
                ScrollView { list }
                    // Half a row more, so the list shows it goes on.
                    .frame(height: (CGFloat(Self.visibleRows) + 0.5) * Self.rowHeight)
                    .onChange(of: focus) { item in
                        guard let item else { return }
                        switch item {
                        case .profile, .action: proxy.scrollTo(item)
                        default: break
                        }
                    }
            }
        } else {
            list
        }
    }

    private func row(_ p: Profile) -> some View {
        let status = model.displayStatus(p)
        let on = isOn(p)
        return chrome(.profile(p.id), minHeight: Self.rowHeight) {
            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 10) {
                    ProfileStatusDot(status: status, size: 8)
                    Text(p.name)
                        .typography(.bodyEmphasized)
                        .foregroundStyle(Palette.fg)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .help(p.name)
                        .frame(maxWidth: .infinity, alignment: .leading)
                    if on || status.allowsAction || (p.type.isCodeOnly && model.hasCode(p)) {
                        PanelCode(profile: p, now: now)
                            .fixedSize()
                            .layoutPriority(1)
                    }
                    if !p.type.isCodeOnly {
                        PanelSwitch(isOn: on, enabled: on || status.allowsAction)
                            .fixedSize()
                            .layoutPriority(1)
                    }
                }
                PanelStatusText(profile: p, status: status, now: now)
                    .padding(.leading, 18)
            }
            .padding(.vertical, 5)
        }
        .id(PanelItem.profile(p.id))
        .accessibilityRepresentation {
            if p.type.isCodeOnly {
                Button(action: { toggle(p) }) {
                    Text(model.hasCode(p) ? String(localized: "Copy code of \(p.name)") : p.name)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .help(p.name)
                }
                .accessibilityHint(Text(hint(p, status)))
                .accessibilityIdentifier(PanelItem.profile(p.id).identifier)
            } else {
                Toggle(isOn: Binding(get: { on }, set: { _ in toggle(p) })) {
                    Text(on ? String(localized: "Disconnect \(p.name)") : String(localized: "Connect \(p.name)"))
                }
                .toggleStyle(.switch)
                .disabled(!on && !status.allowsAction)
                .accessibilityHint(Text(hint(p, status)))
                .accessibilityIdentifier(PanelItem.profile(p.id).identifier)
            }
        }
    }

    /// A menu item: the title on one line (cut in the middle when a profile's name makes it too long, whole in the
    /// tooltip), and its shortcut in `fg3`.
    private func item(_ item: PanelItem, _ title: String, shortcut: String? = nil) -> some View {
        chrome(item, minHeight: 30) {
            HStack(spacing: 10) {
                Text(title)
                    .typography(.body)
                    .foregroundStyle(Palette.fg)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .help(title)
                if let shortcut {
                    Text(verbatim: shortcut).typography(.body).foregroundStyle(Palette.fg3).fixedSize()
                }
            }
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text(title))
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { activate(item) }
        .accessibilityIdentifier(item.identifier)
    }

    /// A profile's code actions, under its name and grouped with it: small buttons in a line, or one under the other
    /// when they do not fit (a longer translation). The shortcuts show beside the copy target's only. An account's
    /// copy actions follow one "Copy" in `fg3` ("Copy  User name  Password  Code ⌘C"), with Type code after them or,
    /// when the line is too short, under them.
    private func actionBar(_ p: Profile, _ actions: [PanelAction], isTarget: Bool) -> some View {
        Group {
            if p.type.isCodeOnly {
                let copies = actions.filter(\.copies)
                let others = actions.filter { !$0.copies }
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 4) {
                        accountCopies(p, copies, isTarget: isTarget)
                        chips(p, others, isTarget: isTarget).padding(.leading, 6)
                    }
                    VStack(alignment: .leading, spacing: 3) {
                        HStack(spacing: 4) { accountCopies(p, copies, isTarget: isTarget) }
                        chips(p, others, isTarget: isTarget)
                    }
                    VStack(alignment: .leading, spacing: 3) { chips(p, actions, isTarget: isTarget) }
                }
            } else {
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 4) { chips(p, actions, isTarget: isTarget) }
                    VStack(alignment: .leading, spacing: 3) { chips(p, actions, isTarget: isTarget) }
                }
            }
        }
        // The buttons' text lines up with the name: the row's inset, the dot and its spacing, less their own inset.
        .padding(.leading, 10 + 8 + 10 - 7)
        .padding(.trailing, 10)
        .padding(.bottom, 6)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func chips(_ p: Profile, _ actions: [PanelAction], isTarget: Bool) -> some View {
        ForEach(actions, id: \.self) { chip($0, p, isTarget: isTarget) }
    }

    /// "Copy", then an account's copy actions by their short titles.
    @ViewBuilder
    private func accountCopies(_ p: Profile, _ actions: [PanelAction], isTarget: Bool) -> some View {
        if !actions.isEmpty {
            Text(String(localized: "Copy"))
                .typography(.rowStatus)
                .foregroundStyle(Palette.fg3)
                .lineLimit(1)
                .fixedSize()
                // In line with the name, like the chips' text; a little apart from the first chip.
                .padding(.leading, 7)
                .padding(.trailing, 2)
                .accessibilityHidden(true)
            ForEach(actions, id: \.self) { chip($0, p, isTarget: isTarget, title: $0.accountTitle) }
        }
    }

    /// One code action: its title in `fg2` on `fill`, the shortcut in `fg3`. VoiceOver and the tooltip name the
    /// profile ("Copy code for Work").
    private func chip(_ action: PanelAction, _ p: Profile, isTarget: Bool, title: String? = nil) -> some View {
        let item = PanelItem.action(action, p.id)
        let label = action.label(p.name)
        return interactive(
            item, shape: RoundedRectangle(cornerRadius: 6, style: .continuous), rest: Palette.fill, hover: Palette.fill2
        ) {
            HStack(spacing: 5) {
                Text(title ?? action.title).foregroundStyle(Palette.fg2)
                if isTarget, let shortcut = action.shortcut {
                    Text(verbatim: shortcut).foregroundStyle(Palette.fg3)
                }
            }
            .typography(.rowStatus)
            .lineLimit(1)
            .fixedSize()
            .padding(.horizontal, 7)
            .frame(minHeight: 22)
        }
        .help(label)
        .id(item)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text(label))
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { activate(item) }
        .accessibilityIdentifier(isTarget ? PanelItem.targetAction(action).identifier : item.identifier)
    }

    /// What rows and items share: the 8 pt rounded highlight under the pointer, a click, and keyboard focus with
    /// the system focus ring (arrow keys and Tab).
    private func chrome<Content: View>(
        _ item: PanelItem, minHeight: CGFloat,
        @ViewBuilder _ content: () -> Content
    ) -> some View {
        interactive(item, shape: RoundedRectangle(cornerRadius: Radius.field, style: .continuous)) {
            content()
                .padding(.horizontal, 10)
                .frame(maxWidth: .infinity, minHeight: minHeight, alignment: .leading)
        }
    }

    /// The highlight under the pointer (`hover`, else `rest`), a click, and keyboard focus with the system focus ring.
    private func interactive<S: Shape, Content: View>(
        _ item: PanelItem, shape: S, rest: Color = .clear, hover: Color = Palette.selection,
        @ViewBuilder _ content: () -> Content
    ) -> some View {
        content()
            .background(shape.fill(hovered == item ? hover : rest))
            .contentShape(shape)
            .onHover { inside in
                if inside {
                    hovered = item
                } else if hovered == item {
                    hovered = nil
                }
            }
            .onTapGesture {
                // A click leaves no focus ring behind; the keyboard brings it back.
                focus = nil
                activate(item)
            }
            .contentShape(.focusEffect, shape)
            .focusable()
            .focused($focus, equals: item)
    }

    // MARK: actions

    private func copyActions(_ p: Profile) -> [PanelAction] {
        if p.type.isCodeOnly {
            var actions: [PanelAction] = []
            if !p.username.isEmpty { actions.append(.copyUsername) }
            if p.passwordMode == .keychain { actions.append(.copyPassword) }
            if model.hasCode(p) { actions.append(.copyCode) }
            return actions
        }
        guard model.hasCode(p) else { return [] }
        return model.canCopyPasswordAndCode(p) ? [.copyCode, .copyPasswordAndCode] : [.copyCode]
    }

    private func shownActions(_ p: Profile, target: Profile?) -> [PanelAction] {
        let isTarget = p.id == target?.id
        guard isTarget || (!p.type.isCodeOnly && model.state(p.id).isConnected) else { return [] }
        let actions = copyActions(p)
        return isTarget && model.prefs.autoType ? actions + [.typeCode] : actions
    }

    /// Everything the keyboard can reach, top to bottom.
    private var items: [PanelItem] {
        let target = model.copyTarget
        let profiles = profiles(including: target)
        let rows: [PanelItem] = profiles.flatMap { p in
            [.profile(p.id)] + shownActions(p, target: target).map { .action($0, p.id) }
        }
        return (profiles.isEmpty ? [.add] : rows) + [.open, .settings, .quit]
    }

    /// The switch is on while the profile is connected or on its way there (connecting, or reconnecting after a
    /// drop); turning it off disconnects or cancels.
    private func isOn(_ p: Profile) -> Bool {
        model.state(p.id).isActive || model.reconnectInfo(p.id) != nil
    }

    private func toggle(_ p: Profile) {
        if p.type.isCodeOnly {
            window.dismiss()
            if model.hasCode(p) {
                model.copyCode(p)
            } else {
                model.selection = p.id
                AppDelegate.shared?.showMainWindow()
            }
            return
        }
        if isOn(p) {
            model.disconnect(p)
            return
        }
        // A type this Mac cannot connect (macOS 15.4): its row says why; nothing is asked or run.
        guard model.connectRefusal(p.type) == nil else { return NSSound.beep() }
        model.connect(p)
        // The credential sheet lives in the main window. `connect` decides from the stored profile whether to ask.
        if model.credentialRequest != nil {
            window.dismiss()
            AppDelegate.shared?.showMainWindow()
        }
    }

    private func activate(_ item: PanelItem) {
        switch item {
        case .profile(let id):
            if let p = model.profile(id) { toggle(p) }
        case .add, .open:
            window.dismiss()
            AppDelegate.shared?.showMainWindow()
        case .action(let action, let id):
            guard let p = model.profile(id) else { return NSSound.beep() }
            perform(action, p)
        case .targetAction(let action):
            guard let target = model.copyTarget, copyActions(target).contains(action) else { return NSSound.beep() }
            perform(action, target)
        case .settings:
            window.dismiss()
            AppDelegate.shared?.showSettings()
        case .quit:
            NSApp.terminate(nil)
        }
    }

    private func perform(_ action: PanelAction, _ p: Profile) {
        window.dismiss()
        switch action {
        case .copyUsername: model.copyUsername(p)
        case .copyPassword: model.copyPassword(p)
        case .copyCode: model.copyCode(p)
        case .copyPasswordAndCode: model.copyPasswordAndCode(p)
        case .typeCode:
            // Typing goes to the field that had the focus before the panel opened; let it get it back first.
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) { model.typeCode(p) }
        }
    }

    /// A key pressed while the panel is the key window; false lets the window have it.
    private func handle(_ key: PanelKey) -> Bool {
        switch key {
        case .up, .down:
            let items = items
            let step = key == .down ? 1 : -1
            if let focus, let i = items.firstIndex(of: focus) {
                self.focus = items[(i + step + items.count) % items.count]
            } else {
                focus = step > 0 ? items.first : items.last
            }
        case .activate:
            guard let focus else { return false }
            activate(focus)
        case .escape:
            window.dismiss()
        case .shortcut(let item):
            activate(item)
        }
        return true
    }

    private func hint(_ p: Profile, _ status: DisplayStatus) -> String {
        let date = now ?? Date()
        var summary = status.summary(at: date)
        if p.type.isCodeOnly, !p.username.isEmpty { summary += ", " + p.username }
        if let t = model.traffic(p) { summary += ", " + t.spoken }
        if model.isCodeLocked(p) { return String(localized: "\(summary), code hidden") }
        guard let c = model.code(for: p, at: date) else { return summary }
        if model.prefs.hideCodes { return String(localized: "\(summary), code hidden") }
        return String(localized: "\(summary), code \(GroupedCodeText.spoken(c.code))")
    }
}

/// The row's status words in the state's color (11.5 medium), redrawn as often as they change.
/// For a connected profile, the tunnel's sent and received bytes follow the words and always show whole.
private struct PanelStatusText: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile
    let status: DisplayStatus
    var now: Date?

    var body: some View {
        if let now {
            text(at: now)
        } else if let interval = status.refreshInterval ?? (model.state(profile.id).isConnected ? 1 : nil) {
            TimelineView(.periodic(from: .now, by: interval)) { text(at: $0.date) }
        } else {
            text(at: Date())
        }
    }

    @ViewBuilder private func text(at date: Date) -> some View {
        // An account has no state: its user name, else "Account".
        let words = Text(profile.type.isCodeOnly ? profile.accountSummary : status.summary(at: date))
            .typography(.rowStatus)
            .foregroundStyle(status.textColor)
            .lineLimit(1)
        if let traffic = model.traffic(profile) {
            // The counters always show whole; the status words give way when the line is too long.
            HStack(spacing: 0) {
                words
                Text(verbatim: " · \(traffic.text)")
                    .typography(.rowStatus)
                    .foregroundStyle(status.textColor)
                    .monospacedDigit()
                    .lineLimit(1)
                    .fixedSize()
                    .layoutPriority(1)
            }
        } else {
            words
        }
    }
}

/// The row's code in SF Mono 13: `fg`, or "••• •••" in `fg3` while it is locked ("Confirm with Touch ID") or codes
/// are hidden (Settings). Nothing for a profile without a code.
private struct PanelCode: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile
    var now: Date?

    var body: some View {
        codeView.help(String(localized: "Current code"))
    }

    @ViewBuilder private var codeView: some View {
        if let now {
            code(at: now)
        } else {
            // On the second, so a new code shows when its window starts.
            TimelineView(.periodic(from: Date(timeIntervalSince1970: Date().timeIntervalSince1970.rounded(.down)), by: 1)) {
                code(at: $0.date)
            }
        }
    }

    @ViewBuilder private func code(at date: Date) -> some View {
        if model.isCodeLocked(profile) {
            GroupedCodeText(code: String(repeating: "0", count: max(6, profile.totp.digits)), hidden: true, style: .rowCode)
                .foregroundStyle(Palette.fg3)
        } else if let c = model.code(for: profile, at: date) {
            GroupedCodeText(code: c.code, hidden: model.prefs.hideCodes, style: .rowCode)
                .foregroundStyle(model.prefs.hideCodes ? Palette.fg3 : Palette.fg)
        }
    }
}

/// The row's switch, 38 × 22: `primary` when on, `fill2` with a hairline when off. The whole row is the control, so
/// the switch is only drawn: it takes no clicks and is hidden from VoiceOver.
private struct PanelSwitch: View {
    let isOn: Bool
    /// Off and dimmed for a profile this Mac cannot connect.
    var enabled = true

    var body: some View {
        ZStack(alignment: isOn ? .trailing : .leading) {
            Capsule()
                .fill(isOn ? Palette.primary : Palette.fill2)
                .edge(Capsule(), isOn ? .clear : Palette.line)
            Circle()
                .fill(isOn ? Palette.onPrimary : .white)
                .shadow(color: .black.opacity(isOn ? 0 : 0.25), radius: 1.5, y: 1)
                .frame(width: 18, height: 18)
                .padding(2)
        }
        .frame(width: 38, height: 22)
        .opacity(enabled ? 1 : 0.4)
        .animation(Motion.colorChange, value: isOn)
        .accessibilityHidden(true)
    }
}

// MARK: - keyboard

/// The keys the panel handles.
private enum PanelKey: Equatable {
    case up, down, activate, escape
    case shortcut(PanelItem)

    init?(_ event: NSEvent) {
        let modifiers = event.modifierFlags.intersection([.command, .shift, .option, .control])
        if modifiers.isEmpty {
            switch Int(event.keyCode) {
            case kVK_UpArrow: self = .up
            case kVK_DownArrow: self = .down
            case kVK_Return, kVK_ANSI_KeypadEnter, kVK_Space: self = .activate
            case kVK_Escape: self = .escape
            default: return nil
            }
            return
        }
        // By the character, as the menus match them, so other keyboard layouts work.
        switch (modifiers, event.charactersIgnoringModifiers?.lowercased()) {
        case (.command, "c"?): self = .shortcut(.targetAction(.copyCode))
        case ([.command, .shift], "c"?): self = .shortcut(.targetAction(.copyPasswordAndCode))
        case (.command, ","?): self = .shortcut(.settings)
        case (.command, "q"?): self = .shortcut(.quit)
        default: return nil
        }
    }
}

/// The panel's window once it is on screen, and closing it.
@MainActor
private final class PanelWindow {
    weak var window: NSWindow?

    /// Closes the panel the way a click on the shield does, so the next click opens it again: through the status
    /// item's button, whose action toggles the window. Closing the window itself would leave SwiftUI taking the
    /// panel for open, and the next click would only "close" it. Does nothing when the panel is not open.
    func dismiss() {
        guard let window, window.isVisible else { return }
        if let button = Self.toggleButton() {
            button.performClick(nil)
        } else {
            window.close()
        }
    }

    /// The window-style menu bar extra's button (SwiftUI's `toggleWindow:`).
    private static func toggleButton() -> NSStatusBarButton? {
        let toggle = NSSelectorFromString("toggleWindow:")
        func find(in view: NSView?) -> NSStatusBarButton? {
            guard let view else { return nil }
            if let button = view as? NSStatusBarButton, button.action == toggle { return button }
            return view.subviews.lazy.compactMap { find(in: $0) }.first
        }
        return NSApp.windows.lazy.compactMap { find(in: $0.contentView) }.first
    }
}

/// The keyboard of the panel. A window-style menu bar extra has none of a menu's: ↑ and ↓ move between the rows and
/// items, Return and Space use the focused one, Escape closes the panel, and ⌘C, ⇧⌘C, ⌘, and ⌘Q run their items
/// whatever has the focus. A local event monitor for key presses in the panel's window, while it is the key window.
private struct PanelKeys: NSViewRepresentable {
    let window: PanelWindow
    let handle: (PanelKey) -> Bool

    func makeNSView(context: Context) -> MonitorView {
        let view = MonitorView()
        view.panel = window
        view.handle = handle
        return view
    }

    func updateNSView(_ view: MonitorView, context: Context) {
        view.panel = window
        view.handle = handle
    }

    static func dismantleNSView(_ view: MonitorView, coordinator: ()) {
        view.stop()
    }

    final class MonitorView: NSView {
        var panel: PanelWindow?
        var handle: ((PanelKey) -> Bool)?
        private var monitor: Any?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            stop()
            panel?.window = window
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                guard let self, let window = self.window, event.window === window, window.isKeyWindow,
                    let key = PanelKey(event), self.handle?(key) == true
                else { return event }
                return nil
            }
        }

        func stop() {
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
        }

        /// Behind the panel's content, and never in the way of a click.
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
    }
}

// MARK: - render

/// The panel as it opens under the menu bar, for the `menubar-panel` renders (RenderSnapshots): a strip of menu bar
/// with the status item (highlighted, as while the panel is open) over the desktop, and the panel on the material that
/// stands in for its window. The composition is a sample, not part of the app.
struct MenuBarPanelPreview: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.colorScheme) private var scheme
    let now: Date

    var body: some View {
        VStack(alignment: .trailing, spacing: 6) {
            statusItem
                .padding(.horizontal, 6)
                .frame(minWidth: 26, minHeight: 22)
                .background(Palette.selection, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                .padding(.trailing, 60)
                .frame(maxWidth: .infinity, minHeight: 30, alignment: .trailing)
                .background(.bar)
            MenuBarPanel(now: now)
                .materialGlass(
                    in: RoundedRectangle(cornerRadius: Radius.panel, style: .continuous),
                    shadow: Elevation.floating
                )
                .padding(.trailing, 24)
        }
        .padding(.bottom, Spacing.xl)
        .frame(width: 440)
        .background(Color(nsColor: .underPageBackgroundColor))
    }

    /// What the menu bar draws for the label: the badges in their colors, or the shield tinted like the menu bar's text.
    @ViewBuilder private var statusItem: some View {
        let icon = MenuBarIcon.image(for: model)
        if icon.isTemplate {
            Image(nsImage: icon).renderingMode(.template).foregroundStyle(Palette.fg)
        } else {
            Image(nsImage: MenuBarIcon.rendered(icon, dark: scheme == .dark))
        }
    }
}
