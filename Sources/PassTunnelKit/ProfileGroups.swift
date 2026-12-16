import Foundation

public enum ProfileGroups {
    public static func clean(_ raw: String) -> String? {
        guard raw.rangeOfCharacter(from: .controlCharacters.union(.newlines)) == nil else { return nil }
        let name = raw.trimmingCharacters(in: .whitespaces)
        return !name.isEmpty && name.count <= 60 ? name : nil
    }

    public static func matches(_ lhs: String, _ rhs: String) -> Bool {
        lhs.compare(rhs, options: [.caseInsensitive, .diacriticInsensitive]) == .orderedSame
    }

    public static func resolved(_ raw: String, in names: [String]) -> String? {
        guard let name = clean(raw) else { return nil }
        return names.first { matches($0, name) } ?? name
    }

    public struct Section {
        public let name: String?
        public fileprivate(set) var profiles: [Profile]
    }

    public static func sections(_ profiles: [Profile]) -> [Section] {
        var result = [Section(name: nil, profiles: [])]
        for p in profiles {
            if p.group.isEmpty {
                result[0].profiles.append(p)
            } else if let i = result.firstIndex(where: { matches($0.name ?? "", p.group) }) {
                result[i].profiles.append(p)
            } else {
                result.append(Section(name: p.group, profiles: [p]))
            }
        }
        return result.filter { !$0.profiles.isEmpty }
    }

    /// Replace only the slots belonging to this section, even when groups interleave on disk.
    public static func move(_ profiles: [Profile], in group: String?, from source: IndexSet, to destination: Int) -> [Profile] {
        let slots = profiles.indices.filter { matches(profiles[$0].group, group ?? "") }
        guard (0...slots.count).contains(destination), source.allSatisfy(slots.indices.contains) else { return profiles }
        var rows = slots.indices.filter { !source.contains($0) }
        rows.insert(contentsOf: source, at: destination - source.count(in: 0..<destination))
        var result = profiles
        for (slot, row) in zip(slots, rows) { result[slot] = profiles[slots[row]] }
        return result
    }

    public enum Target {
        case header(String?)
        case row(String, fraction: Double)

        public static func row(_ id: String, y: Double, height: Double) -> Self {
            .row(id, fraction: height > 0 ? y / height : 0.5)
        }
    }

    public enum Drop: Equatable {
        case none
        case join(String?)
        case prompt(String)
        case insert(String, after: Bool)
    }

    public static func drop(_ id: String, on target: Target, in profiles: [Profile]) -> Drop {
        guard let source = profiles.first(where: { $0.id == id }) else { return .none }
        let group: String?
        switch target {
        case .header(let name):
            if let name, !profiles.contains(where: { matches($0.group, name) }) { return .none }
            group = name
        case .row(let other, let fraction):
            guard id != other, let row = profiles.first(where: { $0.id == other }) else { return .none }
            if fraction < 0.25 || fraction >= 0.75 {
                let after = fraction >= 0.75
                guard inserting(id, beside: other, after: after, in: profiles) != profiles else { return .none }
                return .insert(other, after: after)
            }
            guard !row.group.isEmpty else { return .prompt(other) }
            group = row.group
        }
        return matches(source.group, group ?? "") ? .none : .join(group)
    }

    public static func inserting(_ id: String, beside other: String, after: Bool, in profiles: [Profile]) -> [Profile] {
        guard id != other, var source = profiles.first(where: { $0.id == id }),
            let row = profiles.first(where: { $0.id == other })
        else { return profiles }
        if matches(source.group, row.group) {
            let rows = profiles.filter { matches($0.group, row.group) }
            guard let from = rows.firstIndex(of: source), let to = rows.firstIndex(of: row) else { return profiles }
            return move(profiles, in: row.group, from: IndexSet(integer: from), to: to + (after ? 1 : 0))
        }
        var list = profiles.filter { $0.id != id }
        guard let to = list.firstIndex(of: row) else { return profiles }
        source.group = resolved(row.group, in: list.map(\.group)) ?? ""
        list.insert(source, at: to + (after ? 1 : 0))
        return list
    }

    /// Input is in store order. For a new pair the first ID is the stationary target.
    public static func assigning(_ ids: [String], to group: String, in profiles: [Profile]) -> [Profile] {
        var members = ids.compactMap { id in profiles.first { $0.id == id } }
        guard let anchor = members.first, members.count == ids.count, Set(ids).count == ids.count else { return profiles }
        if members.count == 1 && matches(anchor.group, group) { return profiles }
        var list = profiles.filter { !ids.contains($0.id) }
        let destination: Int
        if let last = list.lastIndex(where: { matches($0.group, group) }) {
            destination = last + 1
        } else {
            destination = profiles.prefix { $0.id != anchor.id }.filter { !ids.contains($0.id) }.count
        }
        for i in members.indices { members[i].group = group }
        list.insert(contentsOf: members, at: destination)
        return list
    }
}
