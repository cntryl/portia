namespace Cntryl.Portia;

readonly record struct ProjectionPassResult(ProjectionCheckpoint Checkpoint, bool ContinueImmediately, int EventsProcessed = 0);
