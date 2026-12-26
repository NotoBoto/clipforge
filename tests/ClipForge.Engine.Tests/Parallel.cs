using Microsoft.VisualStudio.TestTools.UnitTesting;

// The tests with real processes mostly wait. A test must not lean on anything shared with another one.
[assembly: Parallelize(Workers = 8, Scope = ExecutionScope.MethodLevel)]
