// Several tests mutate process-wide environment variables (PATH, TEMP); the
// suite therefore runs serialized so a mutation in one class cannot race with
// a reader in another (the suite is fast enough that this is a non-issue).
[assembly: CollectionBehavior(DisableTestParallelization = true)]
