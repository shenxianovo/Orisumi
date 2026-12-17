import AppKit
import CoreGraphics

enum ScreenState: String {
    case lock = "screen_lock"
    case displaySleep = "display_sleep"
}

struct ScreenStateSource {
    enum Reading: Equatable {
        case state(Bool?), missingLockKey, invalidLockValue
    }
    let read: () -> Reading
    let watch: (@escaping (Bool) -> Void) -> Cancel

    static func lock() -> Self {
        let center = DistributedNotificationCenter.default()
        return Self(read: {
            lockState(CGSessionCopyCurrentDictionary() as? [String: Any])
        }, watch: { changed in
            let observer = ScreenLockNotifications(changed: changed)
            center.addObserver(observer, selector: #selector(ScreenLockNotifications.locked), name: .init("com.apple.screenIsLocked"),
                               object: nil, suspensionBehavior: .deliverImmediately)
            center.addObserver(observer, selector: #selector(ScreenLockNotifications.unlocked), name: .init("com.apple.screenIsUnlocked"),
                               object: nil, suspensionBehavior: .deliverImmediately)
            return { center.removeObserver(observer) }
        })
    }

    static func lockState(_ session: [String: Any]?) -> Reading {
        // The private key is present only while locked (checked on macOS 27): a readable session without it is unlocked.
        guard let session else { return .state(nil) }
        guard let raw = session["CGSSessionScreenIsLocked"] else { return .missingLockKey }
        guard let value = raw as? NSNumber else { return .invalidLockValue }
        if value == 0 { return .state(false) }
        if value == 1 { return .state(true) }
        return .invalidLockValue
    }

    static func displaySleep(_ workspace: NSWorkspace) -> Self {
        let center = workspace.notificationCenter
        return Self(read: {
            var count: UInt32 = 0
            guard CGGetOnlineDisplayList(0, nil, &count) == .success, count > 0 else { return .state(nil) }
            var displays = [CGDirectDisplayID](repeating: 0, count: Int(count))
            var read: UInt32 = 0
            guard CGGetOnlineDisplayList(count, &displays, &read) == .success, read == count,
                  CGGetOnlineDisplayList(0, nil, &count) == .success, read == count,
                  displays.allSatisfy({ $0 != 0 && CGDisplayIsOnline($0) != 0 }) else { return .state(nil) }
            return .state(displays.allSatisfy { CGDisplayIsAsleep($0) != 0 })
        }, watch: { changed in
            let slept = center.addObserver(forName: NSWorkspace.screensDidSleepNotification, object: nil, queue: .main) { _ in changed(true) }
            let woke = center.addObserver(forName: NSWorkspace.screensDidWakeNotification, object: nil, queue: .main) { _ in changed(false) }
            return { center.removeObserver(slept); center.removeObserver(woke) }
        })
    }
}

private final class ScreenLockNotifications: NSObject {
    let changed: (Bool) -> Void
    init(changed: @escaping (Bool) -> Void) { self.changed = changed }

    @objc func locked(_ notification: Notification) { changed(true) }
    @objc func unlocked(_ notification: Notification) { changed(false) }
}

// Screen notifications are independent evidence. Keep observing them even while
// system sleep or a session change interrupts the other channels.
final class ScreenStateObserver {
    private let state: ScreenState
    private let source: ScreenStateSource
    private let events: ObservationEvents
    private let failed: (Error) -> Void
    private var last: Bool?
    private var cancel: Cancel?
    // Counts awake time only: after a sleep, the unlock notification may arrive later than the next check.
    private let now: () -> SuspendingClock.Instant
    private var lockCheck: SuspendingClock.Instant?

    init(_ state: ScreenState, source: ScreenStateSource, events: ObservationEvents, failed: @escaping (Error) -> Void,
         now: @escaping () -> SuspendingClock.Instant = { .now }) {
        self.state = state
        self.source = source
        self.events = events
        self.failed = failed
        self.now = now
    }

    func start() throws {
        cancel = source.watch { [weak self] value in
            guard let self else { return }
            if self.state == .lock {
                self.lockCheck = value ? (self.lockCheck ?? self.now() + .seconds(5)) : nil
            }
            guard value != self.last else { return }
            do {
                try self.events.appendScreenState(self.state, value: value, snapshot: false, at: Date())
                self.last = value
            } catch { self.failed(error) }
        }
        try snapshot()
    }

    func snapshot() throws {
        last = try read(checkLockKey: false)
        try events.appendScreenState(state, value: last, snapshot: true, at: Date())
    }

    func reconcile() throws {
        guard let lockCheck, now() >= lockCheck else { return }
        self.lockCheck = nil
        _ = try read(checkLockKey: true)
    }

    private func read(checkLockKey: Bool) throws -> Bool? {
        switch source.read() {
        case .state(let value): return value
        case .missingLockKey:
            if checkLockKey { try events.broken("screen_lock.key") }
            return false
        case .invalidLockValue:
            try events.broken("screen_lock.value")
            return nil
        }
    }

    func stop() {
        lockCheck = nil
        cancel?()
        cancel = nil
    }
}
