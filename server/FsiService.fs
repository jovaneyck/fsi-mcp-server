module FsiService

open System
open System.IO
open System.Diagnostics
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open System.Collections.Concurrent

type FsiInputSource =
    | Console
    | Api of string
    | FileSync of string

type FsiEvent = {
    EventType: string
    Source: string
    Content: string
    Timestamp: string
    SessionId: string
}

/// Outcome of an API submission that waited for FSI to finish evaluating it.
type FsiRunOutcome =
    | Completed
    | TimedOut of TimeSpan
    | FsiExited

type FsiRunResult = {
    Outcome: FsiRunOutcome
    Output: string list
    Errors: string list
}

/// A submission waiting for its completion sentinel on both stdout and stderr.
type private PendingRun(token: string) =
    member val Token = token
    member val Output = ResizeArray<string>()
    member val Errors = ResizeArray<string>()
    member val StdoutDone = false with get, set
    member val StderrDone = false with get, set
    member val Completion = TaskCompletionSource<FsiRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously)

/// Prefix of the marker printed after each API submission to detect that FSI finished it.
let private sentinelPrefix = "__FSI_MCP_DONE_"

/// FSI prints the result of the sentinel expression right after it.
let private sentinelEcho = "val it: unit = ()"

let private promptPrefix = Regex(@"^(> )+", RegexOptions.Compiled)

let private trimBlankEdges (lines: string seq) =
    lines
    |> Seq.skipWhile String.IsNullOrWhiteSpace
    |> Seq.rev
    |> Seq.skipWhile String.IsNullOrWhiteSpace
    |> Seq.rev
    |> List.ofSeq

type FsiService(logger: ILogger<FsiService>, sessionId: string, ?isStdio: bool) =
    let mutable fsiProcess: Process option = None
    let mutable fsiArgs: string[] = [||]
    let eventQueue = ConcurrentQueue<FsiEvent>()
    let isStdio = defaultArg isStdio false

    // Guards `pending` and `swallowSentinelEcho`; runGate allows one waiting API submission at a time.
    let sync = obj ()
    let runGate = new SemaphoreSlim(1, 1)
    let mutable pending: PendingRun option = None
    let mutable swallowSentinelEcho = false

    let getSourceName = function
        | Console -> "console"
        | Api source -> $"api:{source}"
        | FileSync path -> $"file:{path}"

    let createFsiEvent eventType source content =
        {
            EventType = eventType
            Source = source
            Content = content
            Timestamp = DateTime.UtcNow.ToString("O")
            SessionId = sessionId
        }

    let addEvent (event: FsiEvent) =
        eventQueue.Enqueue(event)

    let tryComplete (run: PendingRun) =
        if run.StdoutDone && run.StderrDone then
            run.Completion.TrySetResult Completed |> ignore

    /// Returns true when the stdout line is internal (sentinel or its echo) and must be hidden.
    let handleStdoutLine (line: string) =
        lock sync (fun () ->
            if line.Contains sentinelPrefix then
                swallowSentinelEcho <- true
                pending
                |> Option.filter (fun run -> line.Contains run.Token)
                |> Option.iter (fun run ->
                    run.StdoutDone <- true
                    tryComplete run)
                true
            elif swallowSentinelEcho && line.Trim() = sentinelEcho then
                swallowSentinelEcho <- false
                true
            else
                swallowSentinelEcho <- false
                pending
                |> Option.filter (fun run -> not run.StdoutDone)
                |> Option.iter (fun run -> run.Output.Add(promptPrefix.Replace(line, "")))
                false)

    /// Returns true when the stderr line is the sentinel and must be hidden.
    let handleStderrLine (line: string) =
        lock sync (fun () ->
            if line.Contains sentinelPrefix then
                pending
                |> Option.filter (fun run -> line.Contains run.Token)
                |> Option.iter (fun run ->
                    run.StderrDone <- true
                    tryComplete run)
                true
            else
                pending
                |> Option.filter (fun run -> not run.StderrDone)
                |> Option.iter (fun run -> run.Errors.Add line)
                false)

    /// False once a restart has replaced `proc`; its late output is then ignored.
    let isCurrent (proc: Process) =
        lock sync (fun () ->
            match fsiProcess with
            | Some current -> obj.ReferenceEquals(current, proc)
            | None -> false)

    /// Fails the waiting run when `proc` ends, unless a restart has already replaced it.
    let failPendingOnExit (proc: Process) =
        lock sync (fun () ->
            if isCurrent proc then
                pending |> Option.iter (fun run -> run.Completion.TrySetResult FsiExited |> ignore))

    let writeRaw (proc: Process) (text: string) =
        proc.StandardInput.WriteLine(text)
        proc.StandardInput.Flush()

    let startProcess (args: string[]) =
        // args holds only the FSI arguments (no program name); pass each one through unchanged.
        let fsiArgs = Array.append [| "fsi" |] args
        let fsiCommand = String.Join(" ", fsiArgs)

        logger.LogDebug("FSI-START: Starting FSI with args: {FsiArgs}", fsiCommand)
        let psi = ProcessStartInfo()
        psi.FileName <- "dotnet"
        fsiArgs |> Array.iter psi.ArgumentList.Add
        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true

        let proc = Process.Start(psi)
        lock sync (fun () -> fsiProcess <- Some proc)
        logger.LogDebug("FSI-START: FSI process started with PID {ProcessId}", proc.Id)

        // Stream all fsi output
        async {
            try
                try
                    let mutable reading = true
                    while reading do
                        let! line = proc.StandardOutput.ReadLineAsync() |> Async.AwaitTask
                        if isNull line then
                            reading <- false
                        elif isCurrent proc && not (handleStdoutLine line) then
                            if not isStdio then Console.WriteLine(line)  // Pipe FSI output to console (suppressed in stdio MCP mode to keep stdout clean for JSON-RPC)
                            createFsiEvent "output" "fsi" line |> addEvent //Fill event queue so MCP clients can follow along
                with
                | ex -> logger.LogError($"Output monitoring error: %s{ex.Message}")
            finally
                failPendingOnExit proc
        } |> Async.Start

        // Log FSI errors and show on console
        async {
            try
                try
                    let mutable reading = true
                    while reading do
                        let! line = proc.StandardError.ReadLineAsync() |> Async.AwaitTask
                        if isNull line then
                            reading <- false
                        elif isCurrent proc && not (handleStderrLine line) then
                            logger.LogDebug("FSI-STDERR: {Line}", line)
                            if not isStdio then
                                Console.WriteLine $"ERROR: %s{line}"
                                Console.Out.Flush()  // Flush immediately for redirected stdout (Rider)

                            // Add error event to queue
                            let event = createFsiEvent "error" "fsi" line
                            addEvent event
                with
                | ex ->
                    logger.LogError(ex, "FSI-ERROR: Error monitoring error")
            finally
                failPendingOnExit proc
        } |> Async.Start

        logger.LogInformation("🚀 FSI started with input/output interception!")
        logger.LogInformation($"⚙️  FSI command: dotnet {fsiCommand}")

        proc

    /// Writes the sentinel after `submit` and waits until FSI echoes it on stdout and stderr.
    /// The caller must hold runGate.
    let runUnlocked (proc: Process) (timeout: TimeSpan) (submit: unit -> Result<string, string>) =
        task {
            let run = PendingRun($"{sentinelPrefix}{Guid.NewGuid():N}__")
            lock sync (fun () -> pending <- Some run)
            try
                match submit () with
                | Error msg -> return Error msg
                | Ok _ ->
                    writeRaw proc $"do printfn \"%%s\" \"{run.Token}\"; eprintfn \"%%s\" \"{run.Token}\";;"

                    let! finished = Task.WhenAny(run.Completion.Task, Task.Delay(timeout))
                    let outcome =
                        if obj.ReferenceEquals(finished, run.Completion.Task) then run.Completion.Task.Result
                        else TimedOut timeout

                    return lock sync (fun () ->
                        pending <- None
                        Ok {
                            Outcome = outcome
                            Output = trimBlankEdges run.Output
                            Errors = trimBlankEdges run.Errors
                        })
            finally
                lock sync (fun () -> pending <- None)
        }

    member _.StartFsi(args: string[]) =
        logger.LogDebug("FSI-START: StartFsi called with {ArgsCount} args", args.Length)
        fsiArgs <- args
        startProcess args

    member _.SendToFsi(code: string, source: FsiInputSource) =
        let sourceName = getSourceName source
        logger.LogDebug("FSI-INPUT: SendToFsi from {Source}: {Code}", sourceName, code.Trim())
        match fsiProcess with
        | Some proc when not proc.HasExited ->
            if source <> Console && not isStdio then //Don't pipe CLI input back to CLI; suppressed in stdio MCP mode.
                Console.WriteLine $"(%s{sourceName})> %s{code.Trim()}"
                Console.Out.Flush()  // Flush immediately for redirected stdout (Rider)

            // Add input event to queue
            let event = createFsiEvent "input" sourceName (code.Trim())
            addEvent event
            //Forward input to wrapped fsi process - send raw input
            logger.LogDebug("FSI-FORWARD: Writing to FSI stdin: {Code}", code.Trim())
            writeRaw proc code
            logger.LogDebug("FSI-FORWARD: Flushed stdin")

            Ok "Code sent to FSI and logged"
        | _ ->
            logger.LogDebug("FSI-ERROR: SendToFsi called but FSI not running")
            Error "FSI not running"

    /// Sends code to FSI and waits until FSI has evaluated it, returning the output and errors it produced.
    /// A missing trailing ';;' is added. Console input arriving meanwhile may show up in the captured output.
    member this.RunAsync(code: string, source: FsiInputSource, timeout: TimeSpan) : Task<Result<FsiRunResult, string>> =
        task {
            do! runGate.WaitAsync()
            try
                match fsiProcess with
                | Some proc when not proc.HasExited ->
                    let submission =
                        if code.TrimEnd().EndsWith(";;") then code else code.TrimEnd() + "\n;;"
                    return! runUnlocked proc timeout (fun () -> this.SendToFsi(submission, source))
                | _ ->
                    return Error "FSI not running"
            finally
                runGate.Release() |> ignore
        }

    /// Kills the FSI process and starts a new one with the same arguments, clearing all session state.
    /// Waits for running API submissions first, then for the new FSI to accept input.
    member _.RestartAsync(source: FsiInputSource, timeout: TimeSpan) : Task<Result<FsiRunResult, string>> =
        task {
            do! runGate.WaitAsync()
            try
                let sourceName = getSourceName source
                logger.LogInformation("FSI-RESTART: Restart requested by {Source}", sourceName)
                match fsiProcess with
                | Some old when not old.HasExited ->
                    old.Kill(entireProcessTree = true)
                    old.WaitForExit(5000) |> ignore
                | _ -> ()

                lock sync (fun () -> swallowSentinelEcho <- false)
                createFsiEvent "restart" sourceName "FSI session restarted" |> addEvent
                if not isStdio then
                    Console.WriteLine $"(%s{sourceName})> FSI session restarted"
                    Console.Out.Flush()

                let proc = startProcess fsiArgs
                return! runUnlocked proc timeout (fun () -> Ok "ready")
            finally
                runGate.Release() |> ignore
        }

    /// Loads a script with '#load' so FSI resolves '__SOURCE_DIRECTORY__', relative '#load'/'#r' paths
    /// and a nuget.config next to the script exactly as 'dotnet fsi script.fsx' would.
    member this.LoadScriptAsync(filePath: string, timeout: TimeSpan) : Task<Result<FsiRunResult, string>> =
        let fullPath = Path.GetFullPath filePath
        if File.Exists fullPath then
            let quoted = fullPath.Replace("\"", "\"\"")
            this.RunAsync($"#load @\"{quoted}\";;", FileSync(Path.GetFileName fullPath), timeout)
        else
            Task.FromResult(Error $"File not found: %s{fullPath}")

    member _.GetRecentEvents(count: int) =
        //TODO: performance, takeLast
        eventQueue.ToArray()
        |> Array.rev
        |> Array.take (min count eventQueue.Count)
        |> Array.rev

    member _.GetAllEvents() =
        eventQueue.ToArray()

    member _.GetSessionId() = sessionId

    member _.Cleanup() =
        match fsiProcess with
        | Some proc when not proc.HasExited ->
            proc.Kill()
            proc.WaitForExit(5000) |> ignore
        | _ -> ()

    interface IDisposable with
        member this.Dispose() = this.Cleanup()
