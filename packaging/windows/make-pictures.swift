#!/usr/bin/env swift  // Draws the picture on the installer's first and last page from the app icon, Resources/AppIcon.icns.
//
//   swift packaging/windows/make-pictures.swift      # on a Mac; writes packaging/windows/pictures/page-*.bmp
//
// The icon on the page's own white. One file for each scale of Windows, because NSIS shows a BMP and would enlarge it roughly.
// 256 colors are enough for flat artwork, and make a third of the size.
import AppKit

let folder = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
let root = folder.deletingLastPathComponent().deletingLastPathComponent()
guard let icon = NSImage(contentsOf: root.appendingPathComponent("Resources/AppIcon.icns")),
    let largest = icon.representations.max(by: { $0.pixelsWide < $1.pixelsWide }), largest.pixelsWide == 1024,
    let artwork = largest.cgImage(forProposedRect: nil, context: nil, hints: nil)?.cropping(to: CGRect(x: 100, y: 100, width: 824, height: 824))
else { fatalError("no icon of 1024 pixels") }

func data<T: FixedWidthInteger>(_ value: T) -> Data { withUnsafeBytes(of: value.littleEndian) { Data($0) } }

for percent in [100, 125, 150, 175, 200] {
    func scaled(_ length: Int) -> Int { (length * percent + 50) / 100 }
    // The free space at the right and below is the page's.
    let (left, top, side) = (scaled(52), scaled(22), scaled(88))
    let (width, height) = (left + side, top + side)
    let context = CGContext(
        data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4, space: CGColorSpace(name: CGColorSpace.sRGB)!,
        bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)!
    context.setFillColor(CGColor(srgbRed: 1, green: 1, blue: 1, alpha: 1))
    context.fill(CGRect(x: 0, y: 0, width: width, height: height))
    context.interpolationQuality = .high
    context.draw(artwork, in: CGRect(x: left, y: 0, width: side, height: side))
    let pixels = context.data!.bindMemory(to: UInt8.self, capacity: width * height * 4)
    let colors = (0..<width * height).map { UInt32(pixels[$0 * 4]) << 16 | UInt32(pixels[$0 * 4 + 1]) << 8 | UInt32(pixels[$0 * 4 + 2]) }

    // Neighbors among the colors become one, the most frequent, until there are 256. The flat areas keep theirs.
    var counts: [UInt32: Int] = [:]
    for color in colors { counts[color, default: 0] += 1 }
    let frequent = counts.sorted { ($0.value, $0.key) > ($1.value, $1.key) }.map(\.key)
    var (palette, places, bits): ([UInt32], [UInt32: Int], UInt32) = ([], [:], 0)
    repeat {
        let mask: UInt32 = (0xFF << bits & 0xFF) * 0x010101
        (palette, places) = ([], [:])
        for color in frequent where places[color & mask] == nil {
            places[color & mask] = palette.count
            palette.append(color)
        }
        bits += 1
        if palette.count <= 256 {
            let row = (width + 3) / 4 * 4
            let start = 14 + 40 + 256 * 4
            var file = Data("BM".utf8) + data(UInt32(start + row * height)) + data(UInt32(0)) + data(UInt32(start))
            let perMeter = Int32((Double(percent) * 0.96 / 0.0254).rounded())
            file += data(UInt32(40)) + data(Int32(width)) + data(Int32(height)) + data(UInt16(1)) + data(UInt16(8)) + data(UInt32(0))
            file += data(UInt32(row * height)) + data(perMeter) + data(perMeter) + data(UInt32(256)) + data(UInt32(0))
            for place in 0..<256 { file += data(place < palette.count ? palette[place] : 0) }
            // From the last line to the first.
            for y in (0..<height).reversed() {
                var line = [UInt8](repeating: 0, count: row)
                for x in 0..<width { line[x] = UInt8(places[colors[y * width + x] & mask]!) }
                file += line
            }
            let target = folder.appendingPathComponent("pictures/page-\(percent).bmp")
            try FileManager.default.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            try file.write(to: target)
            print("\(target.lastPathComponent): \(width) x \(height), \(palette.count) colors, \(file.count) bytes")
        }
    } while palette.count > 256
}
