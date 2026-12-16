import PassTunnelCore
import PassTunnelKit
import SwiftUI
import UniformTypeIdentifiers

struct MoveToGroupMenu: View {
    @EnvironmentObject private var model: AppModel
    let profile: Profile

    var body: some View {
        let names = model.groupNames
        Menu(String(localized: "Move to Group")) {
            ForEach(names, id: \.self) { name in
                Toggle(
                    isOn: Binding(
                        get: { ProfileGroups.matches(name, profile.group) },
                        set: { if $0 { model.moveToGroup(profile, name) } }
                    )
                ) { Text(verbatim: name) }
            }
            if !names.isEmpty { Divider() }
            Button(String(localized: "New Group…")) {
                model.groupPrompt = AppModel.GroupPrompt(profileIDs: [profile.id])
            }
            if !profile.group.isEmpty {
                Button(String(localized: "No Group")) { model.moveToGroup(profile, nil) }
            }
        }
    }
}

struct GroupNameSheet: View {
    @EnvironmentObject private var model: AppModel
    let prompt: AppModel.GroupPrompt
    @State private var name: String
    @FocusState private var focused: Bool

    init(prompt: AppModel.GroupPrompt) {
        self.prompt = prompt
        _name = State(initialValue: prompt.oldName ?? "")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: Spacing.m) {
            Text(prompt.oldName == nil ? String(localized: "New Group") : String(localized: "Rename Group"))
                .typography(.sheetTitle)
            TextField(String(localized: "Group name"), text: $name)
                .focused($focused)
                .accessibilityIdentifier("group.name")
                .onAppear { focused = true }
            if name.trimmingCharacters(in: .whitespaces).count > 60 {
                Text(String(localized: "Use 60 characters or fewer.")).typography(.hint)
            }
            HStack {
                Spacer()
                Button(String(localized: "Cancel")) { model.groupPrompt = nil }
                    .keyboardShortcut(.cancelAction)
                Button(String(localized: "OK")) {
                    model.groupPrompt = nil
                    if let old = prompt.oldName {
                        model.renameGroup(old, name)
                    } else {
                        model.assignGroup(prompt.profileIDs, name)
                    }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(ProfileGroups.clean(name) == nil)
            }
        }
        .padding(Spacing.l)
        .frame(width: 320)
    }
}

struct ProfileGroupHeader: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let name: String
    let profiles: [Profile]

    static func priority(_ status: DisplayStatus) -> Int {
        switch status {
        case .dropped, .failed, .reconnecting: return 4
        case .setupIncomplete, .notResponding, .waitingForCode, .unavailable: return 3
        case .connected, .statusUnavailable: return 2
        case .connecting: return 1
        case .off, .protected, .codeOnly: return 0
        }
    }

    var body: some View {
        let closed = model.isCollapsed(name)
        let status = closed ? profiles.map(model.displayStatus).filter { Self.priority($0) > 0 }.max { Self.priority($0) < Self.priority($1) } : nil
        let count = String(localized: "\(profiles.count) profiles")
        let state = closed ? String(localized: "Collapsed") : String(localized: "Expanded")
        let label = HStack(spacing: Spacing.xs) {
            Image(systemName: "chevron.right")
                .rotationEffect(.degrees(closed ? 0 : 90))
                .offset(x: closed ? -1.5 : 1)
                .animation(reduceMotion ? nil : Motion.colorChange, value: closed)
            Text(verbatim: name).lineLimit(1).truncationMode(.tail)
            Spacer(minLength: 0)
            if let status { ProfileStatusDot(status: status) }
            Text(verbatim: String(profiles.count)).fixedSize()
        }
        .typography(.buttonSmall)
        .foregroundStyle(Palette.fg2)
        .padding(.trailing, 14)
        .contentShape(Rectangle())
        Group {
            if model.isSearching {
                label.accessibilityElement(children: .ignore)
            } else {
                Button {
                    model.toggleGroup(name)
                } label: {
                    label
                }
                .buttonStyle(.plain)
                .accessibilityIdentifier("group.\(name).toggle")
            }
        }
        .help(Text(verbatim: name))
        .accessibilityLabel(Text(verbatim: name))
        .accessibilityValue(Text(verbatim: [count, state, status?.summary(at: model.now)].compactMap { $0 }.joined(separator: ", ")))
        .contextMenu {
            Button(String(localized: "Rename Group…")) { model.groupPrompt = AppModel.GroupPrompt(oldName: name) }
            Button(String(localized: "Ungroup")) { model.ungroup(name) }
        }
        .modifier(ProfileDropTarget(header: name))
    }
}

private let profileDragType = UTType(exportedAs: "com.furkanprlk.passtunnel.sidebar-id", conformingTo: .data)
private let importTypes: [UTType] = [.fileURL, .image]

struct SidebarHover: Equatable {
    let target: UUID
    let action: ProfileGroups.Drop
    let isImport: Bool
}

// The provider retains this token until the drag ends, including cancellation outside the window.
private final class DragLifetime {
    let session = UUID()
    weak var model: AppModel?

    init(_ model: AppModel) { self.model = model }

    deinit {
        DispatchQueue.main.async { [weak model, session] in
            guard let model, model.sidebarDrag?.session == session else { return }
            model.sidebarDrag = nil
            if model.sidebarHover?.isImport == false { model.sidebarHover = nil }
        }
    }
}

struct ProfileDropTarget: ViewModifier {
    @EnvironmentObject private var model: AppModel
    var rowID: String?
    var header: String?
    @State private var height: CGFloat = 0
    @State private var target = UUID()

    func body(content: Content) -> some View {
        let action = model.sidebarHover?.target == target ? model.sidebarHover?.action ?? .none : .none
        Group {
            if let rowID, !model.isSearching {
                content.onDrag {
                    let lifetime = DragLifetime(model)
                    model.sidebarHover = nil
                    model.sidebarDrag = (rowID, lifetime.session)
                    let provider = NSItemProvider()
                    provider.registerDataRepresentation(forTypeIdentifier: profileDragType.identifier, visibility: .ownProcess) { [lifetime] finish in
                        withExtendedLifetime(lifetime) { finish(Data(rowID.utf8), nil) }
                        return nil
                    }
                    return provider
                }
            } else {
                content
            }
        }
        .background {
            GeometryReader { geometry in
                Color.clear.onAppear { height = geometry.size.height }
                    .onChange(of: geometry.size.height) { height = $0 }
            }
            switch action {
            case .join, .prompt: Palette.selection
            case .none, .insert: Color.clear
            }
        }
        .overlay {
            if case .insert(_, let after) = action {
                Color.accentColor.frame(height: 2)
                    .frame(maxHeight: .infinity, alignment: after ? .bottom : .top)
                    .allowsHitTesting(false)
            }
        }
        .onDrop(
            of: importTypes + [profileDragType],
            delegate: ProfileDropDelegate(model: model, target: target) { y in
                rowID.map { .row($0, y: y, height: height) } ?? .header(header)
            })
    }
}

@MainActor
private struct ProfileDropDelegate: DropDelegate {
    let model: AppModel
    let target: UUID
    let destination: (CGFloat) -> ProfileGroups.Target

    func dropEntered(info: DropInfo) { _ = dropUpdated(info: info) }

    func dropExited(info: DropInfo) {
        if model.sidebarHover?.target == target { model.sidebarHover = nil }
    }

    func dropUpdated(info: DropInfo) -> DropProposal? {
        let importing = info.hasItemsConforming(to: importTypes)
        var action = ProfileGroups.Drop.none
        if !importing, !model.isSearching, info.hasItemsConforming(to: [profileDragType]), let id = model.sidebarDrag?.id {
            action = ProfileGroups.drop(id, on: destination(info.location.y), in: model.profiles)
        }
        let hover = SidebarHover(target: target, action: action, isImport: importing)
        if model.sidebarHover != hover { model.sidebarHover = hover }
        return DropProposal(operation: importing ? .copy : action == .none ? .forbidden : .move)
    }

    func performDrop(info: DropInfo) -> Bool {
        model.sidebarHover = nil
        let id = model.sidebarDrag?.id
        model.sidebarDrag = nil
        if info.hasItemsConforming(to: importTypes) {
            return ImportActions.handleDrop(info.itemProviders(for: importTypes))
        }
        guard !model.isSearching, info.hasItemsConforming(to: [profileDragType]), let id else { return false }
        model.handleDrop(id, on: destination(info.location.y))
        return true
    }
}
