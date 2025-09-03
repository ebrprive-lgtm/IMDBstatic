using Xunit;

// Collection definition to isolate tests that mutate global IMDB static state.
// Only tests marked with [Collection("IMDBState")] will be serialized; others may run in parallel.
[CollectionDefinition("IMDBState", DisableParallelization = true)]
public sealed class ImdbStateCollection { }
