var builder = DistributedApplication.CreateBuilder(args);

// Postgres (pgvector), the Api, Workers and Admin projects and the optional Valkey cache
// are added in task T0.3.

builder.Build().Run();
