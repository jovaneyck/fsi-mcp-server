module FsiMcpTools
            
open System.ComponentModel
open System.Threading.Tasks
open ModelContextProtocol.Server

//to test: npx @modelcontextprotocol/inspector
//this uses SSE transport over http://localhost:5000/sse
open Microsoft.Extensions.Logging

/// Long enough for a first-time '#r "nuget: ..."' restore.
let private runTimeout = System.TimeSpan.FromMinutes 2.0

let private formatRun (result: FsiService.FsiRunResult) =
    let hasErrors = result.Errors |> List.exists (fun l -> l.Contains ": error ")
    let status =
        match result.Outcome with
        | FsiService.Completed when hasErrors -> "Completed with errors."
        | FsiService.Completed -> "Completed."
        | FsiService.TimedOut t ->
            $"Still running after {t.TotalSeconds:F0}s; output so far is below. Use GetRecentFsiEvents to follow up."
        | FsiService.FsiExited -> "FSI process exited."
    let section title (lines: string list) =
        if lines.IsEmpty then [] else [ ""; $"{title}:" ] @ lines
    [ status ] @ section "Output" result.Output @ section "Errors" result.Errors
    |> String.concat "\n"

type FsiTools(fsiService: FsiService.FsiService, logger: ILogger<FsiTools>) =
    [<McpServerTool(Name=McpToolNames.SendFSharpCode)>]
    [<Description("Send F# code to the FSI (F# Interactive) session and wait for it to finish. Returns the output and errors FSI produced for this code. End statements with ';;' as with fsi.exe; a missing final ';;' is added.")>]
    member _.SendFSharpCode(agentName: string, code: string) : Task<string> =
        task {
            logger.LogDebug("MCP-TOOL: SendFSharpCode called by {AgentName}: {Code}", agentName, code)
            match! fsiService.RunAsync(code, FsiService.FsiInputSource.Api agentName, runTimeout) with
            | Ok result ->
                logger.LogDebug("MCP-TOOL: SendFSharpCode finished: {Outcome}", result.Outcome)
                return formatRun result
            | Error msg ->
                logger.LogDebug("MCP-TOOL: SendFSharpCode failed: {Message}", msg)
                return $"Error: {msg}"
        }
    
    [<McpServerTool>]
    [<Description("Load and execute an F# script file (.fsx) in the FSI session with #load, so __SOURCE_DIRECTORY__ and relative paths resolve against the script's folder. Waits for it to finish and returns the output and errors.")>]
    member _.LoadFSharpScript(filePath: string) : Task<string> =
        task {
            match! fsiService.LoadScriptAsync(filePath, runTimeout) with
            | Ok result -> return formatRun result
            | Error msg -> return $"Error: {msg}"
        }
    
    [<McpServerTool(Name=McpToolNames.RestartFsi)>]
    [<Description("Restart the FSI session: kills the FSI process and starts a fresh one with the same arguments, clearing all definitions, loaded scripts and package references. Use when old definitions shadow new ones or the session is in a bad state. Waits until the new session accepts input.")>]
    member _.RestartFsi(agentName: string) : Task<string> =
        task {
            logger.LogDebug("MCP-TOOL: RestartFsi called by {AgentName}", agentName)
            match! fsiService.RestartAsync(FsiService.FsiInputSource.Api agentName, runTimeout) with
            | Ok result -> return "FSI session restarted. " + formatRun result
            | Error msg -> return $"Error: {msg}"
        }

    [<McpServerTool(Name=McpToolNames.GetRecentFsiEvents)>]
    [<Description("Get recent FSI events.")>]
    member _.GetRecentFsiEvents(count: int option) : string = 
        let eventCount = defaultArg count 10
        let events = fsiService.GetRecentEvents(eventCount)
        
        if events.Length = 0 then
            "No FSI events available yet. Execute some F# code first."
        else
            let eventStrings = events |> Array.map (fun e -> 
                $"[{e.Timestamp}] {e.EventType.ToUpper()} ({e.Source}): {e.Content}")
            String.concat "\n" eventStrings
    
    [<McpServerTool(Name=McpToolNames.GetFsiStatus)>]
    [<Description("Get information about the FSI service status.")>]
    member _.GetFsiStatus() : string =
        
        let sessionId = fsiService.GetSessionId()
        let totalEvents = fsiService.GetAllEvents().Length
        
        let status = [
            $"🚀 FSI Server Status (Session: {sessionId}):"
            ""
            $"📈 Event Statistics: {totalEvents} total events captured"
            ""
            "💡 Available Tools:"
            "- SendFSharpCode: Execute F# code (triggers real-time notifications)"
            "- LoadFSharpScript: Load .fsx files (triggers real-time notifications)"  
            "- RestartFsi: Start a fresh FSI session"
            "- GetFsiStatus: Get session info and statistics"
            ""
            "🔄 Multi-source Support:"
            "- Console input (direct typing)"
            "- MCP API calls (from agents)"
            ""
        ]
        String.concat "\n" status