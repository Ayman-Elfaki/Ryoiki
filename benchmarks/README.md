# Benchmarks

The queues and everything about saving need Docker, because they run against a real PostgreSQL. Close whatever else keeps the computer busy.

```shell
# Requests, specifications and saving
dotnet run -c Release --project benchmarks/Ryoiki.Benchmarks -- --filter '*'

# Queues: events per second and SQL commands per event. A part of a name runs only what contains it.
dotnet run -c Release --project benchmarks/Ryoiki.Benchmarks -- queues
dotnet run -c Release --project benchmarks/Ryoiki.Benchmarks -- queues waiting

# Source generator and analyzers
dotnet run -c Release --project benchmarks/Ryoiki.Generators.Benchmarks -- --filter '*'
```

The reports are in `artifacts/benchmarks`. To compare, keep the reports of the state before a change, and run both on the same computer.

The number of SQL commands and the allocated memory hardly change from run to run. Times do, most of all those with a database, so do not trust
a difference in them that you have seen only once.
