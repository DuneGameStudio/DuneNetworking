using Xunit;

// PresentationTests and MalformedFrameValidationTests both bind loopback listeners,
// and both pick a port by binding a probe socket, reading the number and releasing
// it. Released numbers go back to the OS pool, so two classes running side by side
// can be handed the same one — and then one test's client reaches the other test's
// listener (or a bind fails under the race). Socket tests here are sequential;
// the pure ones (encryption, mocks) cost nothing to serialize.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
