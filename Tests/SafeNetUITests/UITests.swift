import CoreGraphics
import SafeNetCore
@testable import SafeNetUI

func registerUITests() {
    test("testUIModuleLinks") {
        expectEqual(Metrics.hairlineWidth, 1)
    }

    test("testQuorumSettingsCountCloudflareAmongIPv4Services") {
        expectEqual(IPServiceSet.ipv4Hosts.count, 5)
        expect(IPServiceSet.ipv4Hosts.contains("www.cloudflare.com"))
        expect(!IPServiceSet.ipv4Hosts.contains("1.1.1.1"))
    }
}

func registerMenuAnchorTests() {
    // A 1440×900 notch screen: menu bar 870…900 (AppKit coordinates, y up).
    let screen = (frame: CGRect(x: 0, y: 0, width: 1440, height: 900), visible: CGRect(x: 0, y: 0, width: 1440, height: 870))
    let size = CGSize(width: 300, height: 202)

    test("testMenuWindowUnderVisibleItem") {
        let item = CGRect(x: 500, y: 873, width: 141, height: 24)
        let f = StatusMenu.placement(size: size, itemFrame: item, click: CGPoint(x: 10, y: 10), screens: [screen])!
        expectEqual(f.maxY, 866, "top 4 pt under the menu bar")
        expect(abs(f.midX - item.midX) <= 0.5, "centred under the item: \(f.midX)")
        expectEqual(f.size, size)
    }

    test("testMenuWindowWhenItemHiddenAboveScreen") {
        // Seen on a real Mac with Vorssaint: the item at y = 900 + 59 (above the screen), the user
        // clicked the manager's copy at x = 830 in the bar. MenuBarExtra put the window off-screen.
        let hidden = CGRect(x: 518, y: 935, width: 141, height: 24)
        let f = StatusMenu.placement(size: size, itemFrame: hidden, click: CGPoint(x: 830, y: 885), screens: [screen])!
        expectEqual(f.maxY, 866, "under the bar, not under the hidden item")
        expectEqual(f.midX, 830, "under the click")
    }

    test("testMenuWindowKeptOnScreenAndPerScreen") {
        let edge = CGRect(x: 1400, y: 873, width: 30, height: 24)
        expectEqual(StatusMenu.placement(size: size, itemFrame: edge, click: .zero, screens: [screen])!.maxX, 1434, "pulled back inside")
        let second = (frame: CGRect(x: 1440, y: 0, width: 1920, height: 1080), visible: CGRect(x: 1440, y: 0, width: 1920, height: 1055))
        let onSecond = CGRect(x: 2000, y: 1058, width: 100, height: 22)
        let f = StatusMenu.placement(size: size, itemFrame: onSecond, click: .zero, screens: [screen, second])!
        expectEqual(f.maxY, 1051, "its own screen's bar"); expectEqual(f.midX, 2050)
        let autoHide = (frame: CGRect(x: 0, y: 0, width: 1440, height: 900), visible: CGRect(x: 0, y: 0, width: 1440, height: 900))
        expectEqual(StatusMenu.placement(size: size, itemFrame: nil, click: CGPoint(x: 700, y: 890), screens: [autoHide])!.maxY, 872,
                    "auto-hidden bar: below its height")
        expectEqual(StatusMenu.placement(size: CGSize(width: 300, height: 201.3), itemFrame: nil, click: CGPoint(x: 700, y: 890),
                                         screens: [screen])!.height, 202, "height rounded up, never cut")
        expect(StatusMenu.placement(size: size, itemFrame: nil, click: .zero, screens: []) == nil)
    }
}
