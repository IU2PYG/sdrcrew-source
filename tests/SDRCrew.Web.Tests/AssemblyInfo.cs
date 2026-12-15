// The checks change environment variables and the secret key path: they must not run in parallel.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
