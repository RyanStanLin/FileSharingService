import AppKit
import Darwin
import Foundation
import os
import OSLog

@main
struct FileSharingAgent {
    @MainActor
    static func main() {
        _ = umask(0o077)
        let arguments = CommandLine.arguments.dropFirst().filter { !$0.hasPrefix("-psn_") }
        if arguments == ["version"] {
            print(Telemetry.version)
            return
        }
        #if !FILESHARING_TEST
        guard getuid() >= 501 else { return }
        if let user = EndpointProfile.managedUser, user != NSUserName() { return }
        #endif
        if arguments.count == 2, arguments.first == "terminal-helper" {
            TerminalHelper.serve(rootKey: arguments[arguments.index(after: arguments.startIndex)])
            return
        }
        let launchWatchdog = arguments.first == "run" ? AgentWatchdog() : nil
        if let launchWatchdog, let state = try? LocalState() {
            let maintenance = RestartMaintenance(directory: state.directory)
            if let lease = maintenance.activeLease() {
                Task {
                    await maintenance.waitForRelease(lease)
                    // The loaded job will start the executable at the installation path again.
                    exit(EXIT_SUCCESS)
                }
                withExtendedLifetime(launchWatchdog) { dispatchMain() }
            }
        }
        #if FILESHARING_APP || FILESHARING_TEST
        if arguments.isEmpty || arguments == ["run"] || arguments == ["dialog-helper"] || arguments == ["request-notifications"] {
            let app = NSApplication.shared
            app.setActivationPolicy(.accessory)
            Task { await execute(arguments, launchWatchdog: launchWatchdog); exit(EXIT_SUCCESS) }
            app.run()
            return
        }
        #endif
        Task { await execute(arguments, launchWatchdog: launchWatchdog); exit(EXIT_SUCCESS) }
        dispatchMain()
    }

    @MainActor
    private static func execute(_ arguments: [String], launchWatchdog: AgentWatchdog?) async {
        do {
            #if FILESHARING_APP
            if arguments.isEmpty {
                await FirstLaunch.registerOnOpen()
                return
            }
            if arguments == ["service-status"] {
                try FirstLaunch.check()
                return
            }
            if arguments == ["service-repair"] {
                try await FirstLaunch.repair()
                return
            }
            if arguments == ["service-stop"] {
                try await FirstLaunch.stop()
                return
            }
            if arguments == ["request-notifications"] {
                let allowed = try await DeviceInteractions.requestNotificationPermission()
                print(allowed ? "notificationPermission=allowed" : "notificationPermission=denied")
                return
            }
            if arguments == ["dialog-helper"] {
                await NativeDialog.serve()
                return
            }
            #endif
            switch arguments.first {
            case "roots":
                try updateRoots(LocalState(), arguments: Array(arguments.dropFirst()))
            case nil, "run":
                let watchdog = launchWatchdog ?? AgentWatchdog()
                let state = try LocalState()
                let enrollment = try state.loadOrCreate(homeWritable: EndpointProfile.homeWritable)
                let transport = AgentTransport(enrollment: enrollment, state: state, supportsMaintenance: arguments.first == "run")
                let workspace = NSWorkspace.shared.notificationCenter
                let wake = workspace.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak transport] _ in
                    Task { await transport?.systemDidWake(watchdog: watchdog) }
                }
                defer { workspace.removeObserver(wake) }
                #if FILESHARING_TEST
                let wakeSignal = simulateWake(using: workspace)
                defer { wakeSignal?.cancel() }
                #endif
                await transport.run(watchdog: watchdog)
            default:
                throw AgentError("usage_run_roots_version")
            }
        } catch {
            let reason = (error as? AgentError)?.code ?? "local_operation_failed"
            let failure = error as NSError
            Logger(subsystem: "in.ryanl.filesharing.agent", category: "Startup")
                .error("Startup failed: \(reason, privacy: .public) (\(failure.domain, privacy: .public) \(failure.code, privacy: .public)).")
            FileHandle.standardError.write(Data("FileSharingAgent: \(reason)\n".utf8))
            exit(1)
        }
    }

    #if FILESHARING_TEST
    private static func simulateWake(using workspace: NotificationCenter) -> DispatchSourceSignal? {
        guard ProcessInfo.processInfo.environment["FILESHARING_TEST_WAKE_SIGNAL"] == "1" else { return nil }
        signal(SIGUSR1, SIG_IGN)
        let source = DispatchSource.makeSignalSource(signal: SIGUSR1, queue: .main)
        source.setEventHandler { workspace.post(name: NSWorkspace.didWakeNotification, object: nil) }
        source.resume()
        return source
    }
    #endif

    private static func updateRoots(_ state: LocalState, arguments: [String]) throws {
        guard arguments.count >= 2 else { throw AgentError("usage_roots_add_read_or_write_absolute_path_or_remove_uuid") }
        let count = try state.updateRoots { stored in
            var roots = stored
            switch arguments[0] {
            case "add" where arguments.count == 3 && ["read", "write"].contains(arguments[1]):
                let candidate = try LocalRoot.authorize(path: arguments[2], write: arguments[1] == "write")
                guard roots.count < 24, !roots.contains(where: { $0.path == candidate.path }) else { throw AgentError("root_already_configured") }
                roots.append(candidate)
            case "remove" where arguments.count == 2:
                roots.removeAll { $0.rootKey == arguments[1] }
            default: throw AgentError("invalid_request")
            }
            return roots
        }
        print("Saved \(count) managed directories. Restart the agent to apply the change.")
    }
}

final class AgentWatchdog: @unchecked Sendable {
    private struct Heartbeats: Sendable {
        var main = SuspendingClock.now
        var transport: SuspendingClock.Instant?
        var transportRestart: SuspendingClock.Instant?
    }

    private let heartbeats = OSAllocatedUnfairLock(initialState: Heartbeats())
    private let timer = DispatchSource.makeTimerSource(queue: DispatchQueue(label: "FileSharing.watchdog", qos: .utility))

    init() {
        timer.schedule(deadline: .now() + .seconds(1), repeating: .seconds(1), leeway: .milliseconds(100))
        timer.setEventHandler { [heartbeats] in
            let now = SuspendingClock.now
            let stalled = heartbeats.withLock { ticks -> Bool in
                ticks.main.duration(to: now) > .seconds(25) ||
                    ticks.transport.map { $0.duration(to: now) > .seconds(25) } == true ||
                    ticks.transportRestart.map { $0.duration(to: now) > .seconds(15) } == true
            }
            if stalled {
                Logger(subsystem: "in.ryanl.filesharing.agent", category: "Watchdog")
                    .fault("Agent stopped making progress. Exiting for launchd recovery.")
                Darwin._exit(EX_TEMPFAIL)
            }
            DispatchQueue.main.async {
                heartbeats.withLock { $0.main = .now }
            }
        }
        timer.resume()
    }

    func transportProgress() { heartbeats.withLock { $0.transport = .now } }

    func expectTransportRestart() {
        heartbeats.withLock { ticks in
            if ticks.transportRestart == nil { ticks.transportRestart = .now }
        }
    }

    func transportAttemptStarted() { heartbeats.withLock { $0.transportRestart = nil } }

    deinit { timer.cancel() }
}
