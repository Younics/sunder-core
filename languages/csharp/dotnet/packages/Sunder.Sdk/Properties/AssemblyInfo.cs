using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Sunder.App")]
[assembly: InternalsVisibleTo("Sunder.Sdk.Avalonia")]
[assembly: InternalsVisibleTo("Sunder.Runtime.Host")]
[assembly: InternalsVisibleTo("Sunder.Runtime.Host.Tests")]
[assembly: InternalsVisibleTo("Sunder.Sdk.Worker")]
[assembly: InternalsVisibleTo("Sunder.Sdk.PublicApi.Tests")]
[assembly: InternalsVisibleTo("Sunder.Package.Build")]
// Only the in-process fixture constructs invocation authorities. Individual
// package test projects exercise the same public SDK as the package.
[assembly: InternalsVisibleTo("Sunder.Package.Agent.TestSupport")]
