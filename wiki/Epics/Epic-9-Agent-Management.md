# Choosing an agent

Different steps can call for different roles, such as planning or reviewing a change. The C# API resolves agent settings in `Tamma.Api/Services/Agents/AgentResolverService.cs`. Workflow activities use those settings when dispatching work.

See the [planning workflow](Workflow-Plan-Generation) and the [architecture overview](Architecture).
