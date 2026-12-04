import Foundation
import SafeNetCore
import SafeNetUI

// Two modes of the same binary:
//  - `SafeNetApp --watchdog <parentPID> <journalPath>`: the watchdog child started by the app.
//    No UI, no AppKit: it waits for the parent to die, resumes whatever is still journaled, exits.
//  - `SafeNetApp --install-update <pid> <staged.app> <target.app> <stateDir> <bundleID> <from> <to>`:
//    the self-update helper started by the app right before it quits (UpdateInstaller).
//  - `SafeNetVPNHelper --vpn-helper <uid>`: the built-in VPN's root daemon (VPNHelperDaemon).
//  - `SafeNetApp <command> [args]` (status, allow, panel, config, version): console client of the
//    running app (unix socket); no AppKit, no Dock icon, exits with its own code.
//  - otherwise: the menu-bar app.
let args = CommandLine.arguments
// A peer closing a socket early must never terminate us (all modes; EPIPE is handled at each write).
signal(SIGPIPE, SIG_IGN)
if args.count >= 4, args[1] == "--watchdog", let parent = Int32(args[2]), parent > 1 {
    // Survive Ctrl-C / terminal hang-up aimed at the app's process group: the watchdog's job
    // starts exactly when the parent is gone.
    signal(SIGINT, SIG_IGN)
    signal(SIGHUP, SIG_IGN)
    Freezer.runWatchdog(parent: parent, journal: URL(fileURLWithPath: args[3]))
    exit(0)
} else if args.count >= 2, args[1] == "--watchdog" {
    FileHandle.standardError.write(Data("usage: SafeNetApp --watchdog <parentPID> <journalPath>\n".utf8))
    exit(2)
}

if args.count >= 2, args[1] == "--install-update" {
    // Outlives the app on purpose: it swaps the bundle once the app has exited.
    signal(SIGINT, SIG_IGN)
    signal(SIGHUP, SIG_IGN)
    signal(SIGTERM, SIG_IGN)
    exit(UpdateInstaller.runHelper(arguments: Array(args.dropFirst(2))))
}

if args.count >= 2, args[1] == "--vpn-helper" {
    // Root LaunchDaemon of the built-in VPN (a root-owned copy of this binary).
    exit(VPNHelperDaemon.run(arguments: Array(args.dropFirst(2))))
}

if args.dropFirst().first == "--browser-bridge" {
    exit(BrowserBridge.run(arguments: Array(args.dropFirst(2))))
}

if isCLIInvocation(args) {
    exit(runCLIClient(Array(args.dropFirst()),
                      out: { print($0) },
                      err: { FileHandle.standardError.write(Data(($0 + "\n").utf8)) }))
}

SafeNetMenuApp.main()
