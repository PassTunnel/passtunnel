import PassTunnelKit
import XCTest

final class ProfileGroupsTests: XCTestCase {
    private func profile(_ id: String, _ group: String = "") -> Profile {
        var p = Profile(id: id, name: id, type: .forti)
        p.group = group
        return p
    }

    func testNames() {
        let limit = String(repeating: "é", count: 60)
        XCTAssertEqual(ProfileGroups.clean("  \(limit) "), limit)
        for invalid in ["", "  ", "A\nB", "A\u{2028}B", "A\tB", "A\0", limit + "a"] {
            XCTAssertNil(ProfileGroups.clean(invalid))
        }
        XCTAssertEqual(ProfileGroups.resolved(" work ", in: ["Work"]), "Work")
        XCTAssertEqual(ProfileGroups.resolved("cafe", in: ["Café"]), "Café")
        XCTAssertEqual(ProfileGroups.resolved(" Travel ", in: ["Work"]), "Travel")
    }

    func testSections() {
        let a = profile("a", "Work"), b = profile("b"), c = profile("c", "Travel"), d = profile("d", "work")
        XCTAssertTrue(ProfileGroups.sections([]).isEmpty)
        XCTAssertEqual(ProfileGroups.sections([b]).map(\.name), [nil])
        XCTAssertEqual(ProfileGroups.sections([c, a]).map(\.name), ["Travel", "Work"])
        let sections = ProfileGroups.sections([a, b, c, d])
        XCTAssertEqual(sections.map(\.name), [nil, "Work", "Travel"])
        XCTAssertEqual(sections.map(\.profiles), [[b], [a, d], [c]])
    }

    func testSectionOffsets() {
        let rows = [profile("a", "Work"), profile("b"), profile("c", "work"), profile("d", "Travel"), profile("e", "Work")]
        let moved = ProfileGroups.move(rows, in: "Work", from: IndexSet([0, 1]), to: 3)
        XCTAssertEqual(moved.map(\.id), ["e", "b", "a", "d", "c"])
        XCTAssertEqual(ProfileGroups.move(moved, in: "Work", from: IndexSet(integer: 0), to: 3), rows)
    }

    func testDrops() {
        let a = profile("a", "Work"), b = profile("b"), c = profile("c", "work")
        let rows = [a, b, c, profile("d")]
        func drop(_ id: String, _ target: ProfileGroups.Target) -> ProfileGroups.Drop {
            ProfileGroups.drop(id, on: target, in: rows)
        }
        XCTAssertEqual(drop("a", .header(nil)), .join(nil))
        XCTAssertEqual(drop("b", .header("Work")), .join("Work"))
        XCTAssertEqual(drop("a", .header("work")), .none)
        XCTAssertEqual(drop("a", .row("a", fraction: 0)), .none)
        XCTAssertEqual(drop("a", .row("c", fraction: 0.5)), .none)
        XCTAssertEqual(drop("a", .row("b", y: 0, height: 0)), .prompt("b"))
        XCTAssertEqual(drop("d", .row("b", fraction: 0.5)), .prompt("b"))
        XCTAssertEqual(drop("b", .row("a", fraction: 0.25)), .join("Work"))
        XCTAssertEqual(drop("b", .row("a", fraction: 0.2)), .insert("a", after: false))
        XCTAssertEqual(drop("a", .row("c", fraction: 0.75)), .insert("c", after: true))
        XCTAssertEqual(drop("a", .row("c", fraction: 0)), .none)
        XCTAssertEqual(drop("c", .row("a", fraction: 1)), .none)
        XCTAssertEqual(drop("missing", .header("Work")), .none)
        XCTAssertEqual(drop("b", .row("missing", fraction: 0)), .none)
    }

    func testInsertBeforeAndAfter() {
        let rows = [profile("a", "Work"), profile("b"), profile("c", "Work"), profile("d", "Work")]
        func insert(_ id: String, after: Bool) -> [String] {
            let result = ProfileGroups.inserting(id, beside: "c", after: after, in: rows)
            XCTAssertEqual(result.first { $0.id == id }?.group, "Work")
            return result.map(\.id)
        }
        XCTAssertEqual(insert("a", after: true), ["c", "b", "a", "d"])
        XCTAssertEqual(insert("d", after: false), ["a", "b", "d", "c"])
        XCTAssertEqual(insert("b", after: false), ["a", "b", "c", "d"])
        XCTAssertEqual(insert("b", after: true), ["a", "c", "b", "d"])
    }

    func testAssignOrder() {
        let rows = [profile("a", "Travel"), profile("b", "Work"), profile("c"), profile("d", "work"), profile("e")]
        let joined = ProfileGroups.assigning(["a"], to: "Work", in: rows)
        XCTAssertEqual(joined.map(\.id), ["b", "c", "d", "a", "e"])
        XCTAssertEqual(joined[3].group, "Work")
        XCTAssertEqual(ProfileGroups.assigning(["b"], to: "", in: rows).map(\.id), ["a", "c", "d", "e", "b"])
        let pair = ProfileGroups.assigning(["c", "a"], to: "Lab", in: rows)
        XCTAssertEqual(pair.map(\.id), ["b", "c", "a", "d", "e"])
        XCTAssertEqual(pair.map(\.group), ["Work", "Lab", "Lab", "work", ""])
        XCTAssertEqual(ProfileGroups.assigning(["c", "e"], to: "Lab", in: rows).map(\.id), ["a", "b", "c", "e", "d"])
    }

    func testCodingAndSharing() throws {
        var p = profile("acme")
        let empty = try JSONSerialization.jsonObject(with: JSONCoding.encode(p)) as? [String: Any]
        XCTAssertNil(empty?["group"])
        try ProfileFields.set(&p, key: "group", value: " Work ")
        XCTAssertEqual(ProfileFields.value(p, key: "group"), "Work")
        XCTAssertEqual(try JSONCoding.decode(Profile.self, from: JSONCoding.encode(p)).group, "Work")
        let file = try JSONSerialization.jsonObject(with: ShareFile(profile: p).data()) as? [String: Any]
        XCTAssertNil((file?["profile"] as? [String: Any])?["group"])
        XCTAssertThrowsError(try ProfileFields.set(&p, key: "group", value: "A\nB"))
        try ProfileFields.set(&p, key: "group", value: "")
        XCTAssertEqual(p.group, "")
        for (raw, expected) in [(" Work " as Any, "Work"), ("A\nB", ""), (42, "")] {
            let data = try JSONSerialization.data(withJSONObject: ["id": "acme", "name": "Acme", "group": raw])
            XCTAssertEqual(try JSONCoding.decode(Profile.self, from: data).group, expected)
        }
    }
}
