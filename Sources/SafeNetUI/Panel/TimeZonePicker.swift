import AppKit
import SwiftUI

/// Keep only the selected entry until AppKit is about to display the menu.
struct TimeZonePicker: NSViewRepresentable {
    static let zones = TimeZone.knownTimeZoneIdentifiers.sorted()

    let title: String
    @Binding var selection: String
    var systemLabel: String? = nil

    func makeCoordinator() -> Coordinator { Coordinator(selection: $selection) }

    func makeNSView(context: Context) -> NSPopUpButton {
        let button = NSPopUpButton(frame: .zero, pullsDown: false)
        button.setAccessibilityLabel(title)
        button.target = context.coordinator
        button.action = #selector(Coordinator.choose(_:))
        NotificationCenter.default.addObserver(context.coordinator, selector: #selector(Coordinator.populate(_:)),
                                               name: NSPopUpButton.willPopUpNotification, object: button)
        return button
    }

    static func dismantleNSView(_ button: NSPopUpButton, coordinator: Coordinator) {
        NotificationCenter.default.removeObserver(coordinator, name: NSPopUpButton.willPopUpNotification, object: button)
    }

    func updateNSView(_ button: NSPopUpButton, context: Context) {
        let coordinator = context.coordinator
        coordinator.selection = $selection
        coordinator.systemLabel = systemLabel
        if let systemLabel {
            let index = button.indexOfItem(withRepresentedObject: "system")
            if index >= 0 { button.item(at: index)?.title = systemLabel }
        }
        coordinator.showSelection(in: button)
    }

    final class Coordinator: NSObject {
        var selection: Binding<String>
        var systemLabel: String?
        private var populated = false

        init(selection: Binding<String>) { self.selection = selection }

        func showSelection(in button: NSPopUpButton) {
            let value = selection.wrappedValue
            let index = button.indexOfItem(withRepresentedObject: value)
            if index >= 0 {
                if button.indexOfSelectedItem != index { button.selectItem(at: index) }
            } else {
                if !populated { button.removeAllItems() }
                // Keep a valid alias from config or macOS even if it is absent from the list.
                let title = value == "system" ? systemLabel ?? value : value
                button.addItem(withTitle: title)
                button.lastItem?.representedObject = value
                button.select(button.lastItem)
            }
        }

        @objc func populate(_ notification: Notification) {
            guard !populated, let button = notification.object as? NSPopUpButton else { return }
            populated = true
            let values = systemLabel == nil ? TimeZonePicker.zones : ["system"] + TimeZonePicker.zones
            button.removeAllItems()
            button.addItems(withTitles: values.map { $0 == "system" ? systemLabel ?? $0 : $0 })
            for (item, value) in zip(button.itemArray, values) { item.representedObject = value }
            showSelection(in: button)
        }

        @objc func choose(_ button: NSPopUpButton) {
            guard let value = button.selectedItem?.representedObject as? String, value != selection.wrappedValue else { return }
            selection.wrappedValue = value
        }
    }
}
