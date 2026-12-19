using Xunit;

// Every suite here works with real loopback sockets, and both SessionTests and the close
// soak pick a port by binding a probe socket, reading the number and releasing it. Released
// numbers go straight back to the OS pool, so two classes running side by side can be handed
// the same one — and then one test's client reaches the other test's listener, or a bind
// fails under the race, and a test times out waiting for a connection that went next door.
// The soak adds the other half of the reason: it deliberately runs dozens of threads and
// measures how long a close takes, which is not a measurement worth taking while unrelated
// tests are competing for the same cores.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
