using Xunit.Sdk;
using Xunit.v3;

// Tests from the same class also run at the same time, so slow ones (like the 5-second
// handshake limit) don't add up. A test that changes something shared, like an environment
// variable, needs [Fact(DisableParallelization = true)].
[assembly: Parallelization(Mode = ParallelMode.All)]
