using Xunit;

// The differential tests switch VbsTierOptions, which is process-wide, so tests
// running beside them would pick up whatever tier was last set.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
