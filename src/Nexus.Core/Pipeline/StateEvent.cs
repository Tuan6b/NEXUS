using Nexus.Core.Domain;
using Nexus.Core.Workspace;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Pipeline;

// Discriminated-union style events flowing through the channel pipeline

public abstract record StateEvent;

public record TaskCreatedEvent(TaskItem Task) : StateEvent;

public record ProgressEvent(string TaskId, int Percent, string Note) : StateEvent;

public record TaskCompletedEvent(string TaskId, bool Success, string? Error) : StateEvent;

public record AgentRegisteredEvent(AgentInfo Agent) : StateEvent;

public record AgentStatusChangedEvent(string AgentId, AgentLiveStatus NewStatus) : StateEvent;

public record TaskStatusChangedEvent(string TaskId, TaskStatus NewStatus) : StateEvent;

public record ContractPublishedEvent(string Module, string Method, string Signature) : StateEvent;

public record HeartbeatEvent(string TaskId, DateTimeOffset Timestamp) : StateEvent;

// What a researcher or a check found.
public record TaskReportEvent(string TaskId, string Report) : StateEvent;

// The guard stopped something, or asked about it.
public record GuardNoticeEvent(Guard.GuardNotice Notice) : StateEvent;

// UC-06 step 4: task goes back to PENDING for a respawn; RetryCount persisted by the consumer.
public record TaskRetryingEvent(string TaskId, int RetryCount, string Reason) : StateEvent;

// FR-26: another agent or model takes the task over. Why: what the one before did ("did not respond").
public record TaskMovedEvent(string TaskId, string AgentId, string? Model, string Why) : StateEvent;

// Something about a task that the user should read in the conversation.
public record TaskNoteEvent(string TaskId, string Text) : StateEvent;

// FR-45: persisted so the task can be respawned after a NEXUS restart.
public record TaskContextSavedEvent(TaskContextRecord Context) : StateEvent;

// Human-readable line for the activity log (FR-32). Not persisted.
public record ActivityEvent(string Message) : StateEvent;

public record RunStartedEvent(
    string RunId,
    string Instruction,
    string[] Modules,
    string? BaseCommitHash) : StateEvent;

// Projects, sessions and messages are written by the same single consumer as everything else.
public record ProjectSavedEvent(Project Project) : StateEvent;
public record ProjectRemovedEvent(string Path) : StateEvent;
public record SessionSavedEvent(Session Session) : StateEvent;
public record MessageSavedEvent(ChatMessage Message) : StateEvent;

// A turn is over: the conversation so far goes into the project's .nexus folder.
public record TurnEndedEvent(string SessionId) : StateEvent;

public record RunCompletedEvent(
    string RunId,
    string[] DoneModules,
    string[] FailedModules,
    DateTimeOffset CompletedAt) : StateEvent;
