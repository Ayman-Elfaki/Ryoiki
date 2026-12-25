using System.Collections.Generic;
using System.Linq;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Emitting;

/// <summary>Emits the plumbing around <c>Handle</c>: load, authorize, call, stage, commit.</summary>
internal static class HandlerEmitter
{
    private const string Di = "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";
    private const string KeyedDi = "global::Microsoft.Extensions.DependencyInjection.ServiceProviderKeyedServiceExtensions";
    private const string Success = "global::Ryoiki.Success";
    private const string Delivery = "global::Ryoiki.Delivery";
    private const string TaskOf = "global::System.Threading.Tasks.Task";
    private const string Token = "global::System.Threading.CancellationToken cancellationToken";

    public static string Emit(HandlerModel model, ModuleContext module) => model.Kind switch
    {
        HandlerKind.Feature => Feature(model, model.Feature!, module),
        HandlerKind.Event => Event(model, module),
        _ => Job(model, module),
    };

    private static string Feature(HandlerModel model, FeatureModel feature, ModuleContext module)
    {
        var message = model.Message ?? Success;
        var access = feature.IsPublic ? "public" : "internal";
        var commits = module.Database is not null && !feature.Reads;
        var once = commits && feature.KeepTicks > 0;
        var cached = module.Database is null ? null : feature.Cached;
        var run = $"global::Ryoiki.EntityFrameworkCore.IdempotentRun<{feature.Response}>";
        var code = new CodeWriter();
        using (code.Type(model.Type))
        {
            code.Line("/// <summary>Runs the feature with its whole pipeline. Inject it to call the feature from code.</summary>");
            using (code.Block($"{access} sealed class Handler(global::System.IServiceProvider services)"))
            {
                code.Line("private readonly global::System.IServiceProvider services = services;").Line();
                var parameter = model.Message is null ? $"{Success} message = default" : $"{message} message";
                var execute = $"Execute(message, {(once ? "request, " : "")}cancellationToken)";
                if (once)
                {
                    code.Line($"public {TaskOf}<global::Ryoiki.Result<{feature.Response}>> Handle({parameter}, {Token} = default) => Handle(message, null, cancellationToken);").Line();
                }

                using (code.Block(once
                    ? $"internal async {TaskOf}<global::Ryoiki.Result<{feature.Response}>> Handle({message} message, global::Ryoiki.IdempotencyKey? request, {Token})"
                    : $"public async {TaskOf}<global::Ryoiki.Result<{feature.Response}>> Handle({parameter}, {Token} = default)"))
                {
                    // Behaviors get a denied caller as a result, like any other error.
                    var behaviors = Behaviors(module, model.Behaviors, message, feature.Response);
                    code.Line($"global::Ryoiki.Next<global::Ryoiki.Result<{feature.Response}>> run = () => {(behaviors.Count > 0 ? $"global::Ryoiki.FeatureRuntime.Run(() => {execute})" : execute)};");
                    Around(code, behaviors, "message");
                    if (model.Traced.Count > 0)
                    {
                        // Inside of the trace of the feature, but outside of the behaviors, which may not go on.
                        code.Line("var traced = run;");
                        using (code.Block("run = () =>", "};"))
                        {
                            Traced(code, model.Traced);
                            code.Line("return traced();");
                        }
                    }

                    code.Line($"return await global::Ryoiki.FeatureRuntime.Run({module.Name.Literal()}, {model.Type.Name.Literal()}, {(commits ? $"{UnitOfWork(module)}, " : "")}run);");
                }

                code.Line();
                using (code.Block($"private async {TaskOf}<global::Ryoiki.Result<{feature.Response}>> Execute({message} message, {(once ? "global::Ryoiki.IdempotencyKey? request, " : "")}{Token})"))
                {
                    Admit();
                    if (once)
                    {
                        // Only whoever may call it gets to see the first response, but nothing that has changed since then matters.
                        code.Line($"return await {run}.Once(");
                        code.Line($"    {Resolve(module.Database!.FullName)}, {$"{module.Name}.{model.Type.Name}".Literal()}, request, {Resolve("global::Ryoiki.ICurrentUser")},");
                        code.Line($"    {Resolve("global::System.TimeProvider")}, global::System.TimeSpan.FromTicks({feature.KeepTicks}L), once => Decide(message, once, cancellationToken), cancellationToken);");
                    }
                    else if (cached is not null)
                    {
                        code.Line($"return await {Resolve("global::Ryoiki.EntityFrameworkCore.CachedResponses")}.Get(");
                        code.Line($"    {$"{module.Name}.{model.Type.Name}".Literal()}, message, global::System.TimeSpan.FromTicks({cached.Ticks}L), Aggregates, () => Decide(message, cancellationToken));");
                    }
                    else
                    {
                        DecideOrStartOver();
                    }
                }

                if (cached is not null)
                {
                    code.Line().Line("/// <summary>What empties the cache.</summary>");
                    code.Line($"private static readonly global::System.Type[] Aggregates = [{string.Join(", ", cached.Aggregates.Select(aggregate => $"typeof({aggregate})"))}];");
                }

                if (once || cached is not null)
                {
                    code.Line();
                    using (code.Block($"private async {TaskOf}<global::Ryoiki.Result<{feature.Response}>> Decide({message} message, {(once ? $"{run} once, " : "")}{Token})"))
                    {
                        DecideOrStartOver();
                    }
                }

                if (feature.CanCheck)
                {
                    code.Line().Line("/// <summary>Whether the feature would come as far as <c>Handle</c>. It changes nothing, and behaviors do not run.</summary>");
                    code.Line($"public {TaskOf}<global::Ryoiki.Result<{Success}>> Check({parameter}, {Token} = default) => global::Ryoiki.FeatureRuntime.Run(() => Examine(message, cancellationToken));").Line();
                    using (code.Block($"private async {TaskOf}<global::Ryoiki.Result<{Success}>> Examine({message} message, {Token})"))
                    {
                        Admit();
                        LateValidate();
                        Prepare(code, model, module, error => error, StatePolicies());
                        code.Line($"return default({Success});");
                    }
                }
            }

            if (feature.Route is not null && module.HasAspNetCore)
            {
                Endpoint(code, model, feature, module, message);
            }
        }

        return code.ToString();

        // What can be said without looking at anything that the feature may change.
        void Admit()
        {
            if (feature.Validate is { IsLate: false })
            {
                Validate(feature.Validate);
            }

            // A feature without a route is called by code, often where nobody is signed in.
            var shared = feature.Route is null || feature.AllowsAnyone ? [] : module.Policies.Concat(feature.Group?.Policies ?? []).Except(feature.Policies);
            Policies(code, shared.Concat(feature.Policies.Where(policy => policy.Scope != PolicyScope.State)));
        }

        void LateValidate()
        {
            if (feature.Validate is { IsLate: true })
            {
                Validate(feature.Validate);
            }
        }

        IEnumerable<PolicyModel> StatePolicies() => feature.Policies.Where(policy => policy.Scope == PolicyScope.State);

        void DecideOrStartOver()
        {
            LateValidate();
            if (commits && feature.Retries > 0)
            {
                using (code.Block($"for (var retries = {feature.Retries}; ; retries--)"))
                {
                    Decide(startsOver: true);
                }
            }
            else
            {
                Decide(startsOver: false);
            }
        }

        void Validate(ValidateModel validate)
        {
            const string Violations = "global::System.Collections.Generic.List<global::Ryoiki.Violation> violations";
            var call = $"{model.Type.FullName}.Validate({string.Join(", ", validate.Arguments.Select(argument => Value(argument, module)))})";
            if (validate.IsStream)
            {
                code.Line($"{Violations} = [];");
                using (code.Block($"await foreach (var violation in global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.WithCancellation({call}, cancellationToken))"))
                {
                    code.Line("violations.Add(violation);");
                }

                code.Line();
            }
            else
            {
                code.Line($"{Violations} = [.. {(validate.IsAsync ? "await " : "")}{call}];");
            }

            using (code.Block("if (violations.Count > 0)"))
            {
                code.Line("return new global::Ryoiki.Error.Validation(violations);");
            }

            code.Line();
        }

        void Decide(bool startsOver)
        {
            Body(code, model, module, commits, error => error, StatePolicies());
            var response = model.Outcome switch
            {
                Outcome.Decision when feature.HasRespond => $"{model.Type.FullName}.Respond({string.Join(", ", model.Decided.Select((_, i) => $"state{Suffix(model, i)}!"))})",
                Outcome.Value or Outcome.ResultOfValue => "outcome",
                _ => $"default({Success})",
            };
            if (once)
            {
                if (model.Outcome == Outcome.ResultOfValue)
                {
                    code.Line($"outcome.TryGetValue(out {feature.Response}? response);");
                    code.Line("once.Keep(response!);");
                }
                else
                {
                    code.Line($"var response = {response};");
                    code.Line("once.Keep(response);");
                }

                response = $"response{(model.Outcome == Outcome.ResultOfValue ? "!" : "")}";
            }

            if (commits)
            {
                code.Line($"var committed = await {UnitOfWork(module)}.Commit(cancellationToken);");
                if (startsOver)
                {
                    using (code.Block($"if (retries > 0 && global::Ryoiki.FeatureRuntime.StartsOver(committed, {UnitOfWork(module)}){(once ? " && !await once.IsRepeated(cancellationToken)" : "")})"))
                    {
                        code.Line("continue;");
                    }
                }

                ReturnIfFailed(code, "committed", "conflict", error => error);
            }

            code.Line($"return {response};");
        }
    }

    private static string Event(HandlerModel model, ModuleContext module)
    {
        var code = new CodeWriter();
        using (code.Type(model.Type))
        {
            using (code.Block($"internal static {TaskOf}<{Delivery}> Deliver(global::System.IServiceProvider services, global::Ryoiki.EventEnvelope envelope, string handler, {Token})"))
            {
                code.Line($"var message = envelope.Read<{model.Message}>();");
                Traced(code, model.Traced);

                // Without a database there is nothing that remembers it, and then it runs wherever the event comes.
                code.Line(Once(model.EveryHost ? module with { Database = null } : module, "Execute(services, message, cancellationToken)", Wrap(code, Behaviors(module, model.Behaviors, model.Message!))));
            }

            code.Line();
            using (code.Block($"private static async {TaskOf}<{Delivery}> Execute(global::System.IServiceProvider services, {model.Message} message, {Token})"))
            {
                Body(code, model, module, commits: true, error => $"{Delivery}.From({error})", []);
                code.Line($"return new {Delivery}.Done();");
            }

            GaveUp(code, model, "global::Ryoiki.EventEnvelope envelope", () => code.Line($"var message = envelope.Read<{model.Message}>();"));
        }

        return code.ToString();
    }

    /// <summary>The types of the behaviors around something. Those of the module come first, which makes them outermost.</summary>
    /// <param name="message">What they see the message as.</param>
    /// <param name="response">Of a feature. Null for an event handler, job or workflow.</param>
    private static List<string> Behaviors(ModuleContext module, IEnumerable<BehaviorModel> own, string message, string? response = null) =>
    [
        .. module.Behaviors.Concat(own)
            .Where(behavior => behavior.Kind != (response is null ? BehaviorKind.Feature : BehaviorKind.Work))
            .Select(behavior => $"{behavior.Type}<{message}{(behavior.Kind, response) switch
            {
                (BehaviorKind.Work, _) => "",
                (BehaviorKind.Feature, _) => $", {response}",
                (_, null) => $", {Delivery}",
                _ => $", global::Ryoiki.Result<{response}>",
            }}>"),
    ];

    /// <summary>Emits what puts behaviors around <c>run</c>.</summary>
    private static void Around(CodeWriter code, List<string> behaviors, string message)
    {
        for (var i = behaviors.Count - 1; i >= 0; i--)
        {
            code.Line($"var next{i} = run;");
            code.Line($"run = () => global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.GetServiceOrCreateInstance<{behaviors[i]}>(services).Handle({message}, next{i}, cancellationToken);");
        }
    }

    /// <summary>Emits a function that puts the behaviors around a handler or job, for what decides whether they run at all.</summary>
    /// <returns>Whether there are any.</returns>
    private static bool Wrap(CodeWriter code, List<string> behaviors, string message = "message")
    {
        if (behaviors.Count == 0)
        {
            return false;
        }

        code.Line();
        using (code.Block($"global::Ryoiki.Next<{Delivery}> Wrap(global::Ryoiki.Next<{Delivery}> run)"))
        {
            Around(code, behaviors, message);
            code.Line("return run;");
        }

        code.Line();
        return true;
    }

    private static void Traced(CodeWriter code, IEnumerable<TracedModel> properties)
    {
        foreach (var property in properties)
        {
            code.Line($"global::Ryoiki.Telemetry.Trace({property.Tag.Literal()}, message.{property.Property});");
        }
    }

    private static string Job(HandlerModel model, ModuleContext module)
    {
        var job = model.Job!;
        var once = job.Key?.UniqueForTicks > 0 && module.Database is not null;
        var parameter = job.Batch > 0 ? $"global::System.Collections.Generic.IReadOnlyList<{model.Message}>" : model.Message;
        var behaviors = Behaviors(module, model.Behaviors, parameter ?? Success);
        var execute = $"Execute(services, {(parameter is null ? "" : "message, ")}cancellationToken)";
        var code = new CodeWriter();
        using (code.Type(model.Type))
        {
            if (model.Message is not null)
            {
                code.Line("/// <summary>Queues this job in the current unit of work. It runs once the change is committed and the time has come.</summary>");
                using (code.Block($"{(job.ArgsArePublic ? "public" : "internal")} static void Enqueue(global::Ryoiki.IJobScheduler scheduler, {model.Message} args, global::System.DateTimeOffset due)"))
                {
                    code.Line($"scheduler.Enqueue({job.Name.Literal()}, args, due{(job.Key is null ? "" : $", {Key($"args.{job.Key.Property}")}")}{Expires()});");
                }

                code.Line();
                if (job.Key is not null)
                {
                    code.Line("/// <summary>Skips the jobs with this key that have not started, or that wait for another attempt, once the change is committed. What already runs goes on.</summary>");
                    using (code.Block($"{(job.ArgsArePublic ? "public" : "internal")} static void Cancel(global::Ryoiki.IJobScheduler scheduler, {job.Key.Type} key)"))
                    {
                        code.Line($"scheduler.Cancel({job.Name.Literal()}, {Key("key")});");
                    }

                    code.Line();
                    code.Line("/// <summary>Moves the jobs that <c>Cancel</c> would skip to another time. Does nothing if there are none.</summary>");
                    using (code.Block($"{(job.ArgsArePublic ? "public" : "internal")} static void Reschedule(global::Ryoiki.IJobScheduler scheduler, {job.Key.Type} key, global::System.DateTimeOffset due)"))
                    {
                        code.Line($"scheduler.Reschedule({job.Name.Literal()}, {Key("key")}, due{Expires()});");
                    }

                    code.Line();
                }
            }

            if (job.Batch > 0)
            {
                code.Line($"internal static {TaskOf}<{Delivery}> Run(global::System.IServiceProvider services, string? args, {Token}) => RunBatch(services, [args], cancellationToken);").Line();
            }

            using (code.Block(job.Batch > 0
                ? $"internal static async {TaskOf}<{Delivery}> RunBatch(global::System.IServiceProvider services, global::System.Collections.Generic.IReadOnlyList<string?> batch, {Token})"
                : $"internal static async {TaskOf}<{Delivery}> Run(global::System.IServiceProvider services, string? args, {Token})"))
            {
                if (job.Batch > 0)
                {
                    code.Line("var message = global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Select(batch, Read));");
                    using (code.Block($"static {model.Message} Read(string? args)"))
                    {
                        ReadArguments();
                        code.Line("return message;");
                    }

                    code.Line();
                }
                else if (model.Message is not null)
                {
                    ReadArguments();
                }

                if (job.Batch == 0)
                {
                    Traced(code, model.Traced);
                }

                foreach (var property in job.Batch > 0 ? model.Traced : [])
                {
                    code.Line($"global::Ryoiki.Telemetry.TraceAll({property.Tag.Literal()}, global::System.Linq.Enumerable.Select(message, static item => (object?)item.{property.Property}));");
                }

                var isWrapped = Wrap(code, behaviors, parameter is null ? $"default({Success})" : "message");
                if (once)
                {
                    code.Line($"return await global::Ryoiki.EntityFrameworkCore.JobRuns.Once({Resolve(module.Database!.FullName)}, {job.Name.Literal()}, {Key($"message.{job.Key!.Property}")}, global::System.TimeSpan.FromTicks({job.Key.UniqueForTicks}L), {Resolve("global::System.TimeProvider")}, () => {execute}, cancellationToken{(isWrapped ? ", Wrap" : "")});");
                }
                else if (isWrapped)
                {
                    code.Line($"return await Wrap(() => global::Ryoiki.WorkRuntime.Run({(module.Database is null ? "null" : UnitOfWork(module))}, () => {execute}))();");
                }
                else
                {
                    Execute();
                }
            }

            if (once || behaviors.Count > 0)
            {
                code.Line();
                using (code.Block($"private static async {TaskOf}<{Delivery}> Execute(global::System.IServiceProvider services, {(parameter is null ? "" : $"{parameter} message, ")}{Token})"))
                {
                    Execute();
                }
            }

            GaveUp(code, model, "string? args", ReadArguments);
        }

        return code.ToString();

        void Execute()
        {
            Body(code, model, module, commits: true, error => $"{Delivery}.From({error})", []);
            code.Line(once || module.Database is null
                ? $"return new {Delivery}.Done();"
                : $"return {Delivery}.From(await {UnitOfWork(module)}.Commit(cancellationToken));");
        }

        static string Key(string value) => $"global::Ryoiki.JobKey.Of({value})";

        string Expires() => job.ExpiresAfterTicks == 0 ? "" : $", expires: due + global::System.TimeSpan.FromTicks({job.ExpiresAfterTicks}L)";

        void ReadArguments()
        {
            code.Line($"var message = global::System.Text.Json.JsonSerializer.Deserialize<{model.Message}>(args ?? \"null\", global::Ryoiki.StoredJson.Options)");
            code.Line($"    ?? throw new global::System.Text.Json.JsonException(\"The job {job.Name} was queued without arguments.\");");
        }
    }

    /// <summary>Lets the registration call the <c>GaveUp</c> of a handler or job, which is usually private.</summary>
    private static void GaveUp(CodeWriter code, HandlerModel model, string source, System.Action readMessage)
    {
        if (model.GaveUp is null)
        {
            return;
        }

        code.Line();
        using (code.Block($"internal static global::Ryoiki.IEvent? OnGaveUp({source}, global::Ryoiki.Failure failure)"))
        {
            if (model.GaveUp.Contains("message"))
            {
                readMessage();
            }

            code.Line($"return {model.Type.FullName}.GaveUp({model.GaveUp});");
        }
    }

    public static string Workflow(AggregateModel model, ModuleContext module)
    {
        var (workflow, id) = (model.Type.FullName, model.IdType);
        var store = $"{Resolve($"global::Ryoiki.IWorkflowStore<{workflow}, {id}>")}";
        var code = new CodeWriter();
        using (code.Type(model.Type))
        using (code.Block("internal static class Runtime"))
        {
            var first = true;
            foreach (var group in EventGroups(model))
            {
                Separate();
                var start = group.FirstOrDefault(handler => handler.State is null);
                var advances = group.Where(handler => handler.State is not null).ToList();
                using (code.Block($"internal static {TaskOf}<{Delivery}> {EventMethod(model, group.Key.Event)}(global::System.IServiceProvider services, global::Ryoiki.EventEnvelope envelope, string handler, {Token})"))
                {
                    code.Line($"var message = envelope.Read<{group.Key.Event}>();");
                    Traced(code, group.First().Traced);
                    code.Line($"global::System.Func<{workflow}, global::Ryoiki.Decision<{workflow}>?> advance = current => current switch");
                    code.Line("{");
                    foreach (var handler in advances)
                    {
                        code.Line($"    {handler.StateType} state => state.{handler.Method.Escaped()}(message).As<{workflow}>(),");
                    }

                    if (advances.Count < model.States.Count)
                    {
                        code.Line("    _ => null,");
                    }

                    code.Line("};");
                    var early = model.States.Where(state =>
                        advances.All(handler => handler.State != state.Name) && advances.Any(handler => state.Later.Contains(handler.State!))).ToList();
                    code.Line($"global::System.Func<{workflow}, bool> isEarly = static current => {(early.Count == 0 ? "false" : $"current is {string.Join(" or ", early.Select(state => state.Type))}")};");
                    var begin = start is null ? "null" : $"() => {workflow}.{start.Method.Escaped()}(message).As<{workflow}>()";
                    code.Line(Once(module,
                        $"global::Ryoiki.WorkflowRuntime.Deliver<{workflow}, {id}>({store}, message.{group.First().Key!.Escaped()}, {group.Key.EventName.Literal()}, {begin}, advance, isEarly, cancellationToken{(group.Any(handler => handler.IgnoresMissing == true) ? ", ignoreMissing: true" : "")}{(group.Any(handler => handler.IgnoresLate == true) ? ", ignoreLate: true" : "")})",
                        Wrap(code, Behaviors(module, model.Behaviors, group.Key.Event))));
                }
            }

            foreach (var handler in model.Handlers.Where(handler => handler.IsTimeout))
            {
                Separate();
                using (code.Block($"internal static async {TaskOf}<{Delivery}> {TimeoutMethod(handler)}(global::System.IServiceProvider services, string? args, {Token})"))
                {
                    code.Line("var timeout = global::System.Text.Json.JsonSerializer.Deserialize<global::Ryoiki.TimeoutArgs>(args ?? \"null\", global::Ryoiki.StoredJson.Options)!;");
                    var deadline = handler.At is null ? "null" : $"static state => state.{handler.At.Escaped()}";
                    if (Wrap(code, Behaviors(module, model.Behaviors, "global::Ryoiki.TimeoutArgs"), "timeout"))
                    {
                        code.Line($"return await Wrap(() => global::Ryoiki.WorkRuntime.Run({UnitOfWork(module)}, Execute))();").Line();
                        using (code.Block($"async {TaskOf}<{Delivery}> Execute()"))
                        {
                            Expire();
                        }
                    }
                    else
                    {
                        Expire();
                    }

                    void Expire()
                    {
                        code.Line($"var delivery = await global::Ryoiki.WorkflowRuntime.Expire<{workflow}, {id}, {handler.StateType}>({store}, timeout, {deadline}, static state => state.{handler.Method.Escaped()}().As<{workflow}>(), cancellationToken{(model.HasHistory ? $", {PersistenceEmitter.TimeoutJob(model, handler).Literal()}" : "")});");
                        code.Line($"return delivery is {Delivery}.Done ? {Delivery}.From(await {UnitOfWork(module)}.Commit(cancellationToken)) : delivery;");
                    }
                }
            }

            void Separate()
            {
                if (!first)
                {
                    code.Line();
                }

                first = false;
            }
        }

        return code.ToString();
    }

    public static IEnumerable<IGrouping<(string Event, string EventName, int EventVersion), WorkflowHandler>> EventGroups(AggregateModel model) =>
        model.Handlers.Where(handler => handler.Event is not null)
            .GroupBy(handler => (handler.Event!, handler.EventName, handler.EventVersion));

    /// <summary>Named after the event, with its namespace only if the workflow handles another one of the same name.</summary>
    public static string EventMethod(AggregateModel model, string @event)
    {
        return "On" + (EventGroups(model).Count(group => Simple(group.Key.Event) == Simple(@event)) == 1
            ? Simple(@event)
            : @event.Replace("global::", "").Replace('.', '_'));

        static string Simple(string name) => name.Substring(name.LastIndexOfAny(['.', ':']) + 1);
    }

    public static string TimeoutMethod(WorkflowHandler handler) => $"{handler.State}{handler.Method}";

    private static void Endpoint(CodeWriter code, HandlerModel model, FeatureModel feature, ModuleContext module, string message)
    {
        code.Line();
        using (code.Block("internal static void MapEndpoint(global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints)"))
        {
            code.Line($"global::Ryoiki.AspNetCore.FeatureEndpoints.Map<{message}, {feature.Response}>(");
            var endpoints = feature.Group is { Prefix: not "" } group
                ? $"global::Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGroup(endpoints, {group.Prefix.Literal()})"
                : "endpoints";
            code.Line($"    {endpoints}, {feature.Verb.Literal()}, {feature.Route.Literal()}, {module.Name.Literal()}, {model.Type.Name.Literal()}, {(feature.AllowsAnyone ? "true" : "false")},");
            code.Line($"    [{(module.Type is null ? "" : $"typeof({module.Type}), ")}{(feature.Group is null ? "" : $"typeof({feature.Group.Type}), ")}typeof({model.Type.FullName})], ReadRequest,");
            string?[] options =
            [
                feature.Body is null ? null : $"Body = global::Ryoiki.AspNetCore.BodyKind.{feature.Body}",
                feature.Stream is null ? null : $"Stream = global::Ryoiki.AspNetCore.ResponseStreams.{feature.Stream}()",
                feature.ETag is null ? null : $"ETag = static response => response.{feature.ETag}",
                feature.Wire.FirstOrDefault(property => property.Source == WireSource.IfMatch) is { } version ? $"IfMatch = {version.Name.Literal()}" : null,
                feature.KeepTicks == 0 || module.Database is null ? null : $"Once = static (services, message, request, cancellationToken) => {Resolve("Handler")}.Handle(message, request, cancellationToken)",
                !feature.CanCheck ? null : $"Check = static (services, message, cancellationToken) => {Resolve("Handler")}.Check(message, cancellationToken)",
            ];
            var set = options.Where(option => option is not null).ToList();
            code.Line($"    static (services, message, cancellationToken) => {Resolve("Handler")}.Handle(message, cancellationToken){(set.Count == 0 ? ");" : ",")}");
            if (set.Count > 0)
            {
                code.Line($"    new() {{ {string.Join(", ", set)} }});");
            }
        }

        code.Line();
        using (code.Block($"private static bool ReadRequest(global::Ryoiki.AspNetCore.RequestReader reader, out {message} message)"))
        {
            for (var i = 0; i < feature.Wire.Count; i++)
            {
                code.Line($"var value{i} = {Read(feature.Wire[i], message)};");
            }

            var values = string.Join(", ", feature.Wire.Select((_, i) => $"value{i}"));
            code.Line(model.Message is null ? "message = default;" : $"message = reader.IsValid ? new {message}({values}) : null!;");
            code.Line("return reader.IsValid;");
        }
    }

    private static string Read(WireModel wire, string owner)
    {
        if (wire.Source == WireSource.IfMatch)
        {
            return $"reader.IfMatch(isRequired: {(wire.Nullable ? "false" : "true")}, allowsAny: {(wire.AllowsAny ? "true" : "false")}){(wire.Nullable ? "" : ".GetValueOrDefault()")}";
        }

        var name = (wire.Key ?? CamelCase(wire.Name)).Literal();
        var isRequired = $"isRequired: {(wire.Nullable ? "false" : "true")}";
        switch (wire.Kind)
        {
            case WireKind.Bytes:
            case WireKind.Text:
                return $"reader.{wire.Kind}({isRequired}){(wire.Nullable ? "" : "!")}";
            case WireKind.Stream:
                return "reader.Stream()";
            case WireKind.File:
            case WireKind.Files:
                return $"reader.{wire.Kind}({name}, {isRequired}){(wire.Nullable ? "" : "!")}";
            case WireKind.Change:
                var changed = wire.Children[0];
                return $"reader.{(!changed.Nullable ? "Change" : changed.IsStruct ? "ChangeOrNullStruct" : "ChangeOrNull")}<{changed.Type}>({name}, {Reader(changed, owner)})";
        }

        var from = wire.Source switch
        {
            WireSource.Header => $"reader.Headers(isList: {(wire.Kind is WireKind.List or WireKind.Collection or WireKind.NonEmpty ? "true" : "false")})",
            WireSource.Cookie => "reader.Cookies()",
            _ => "reader",
        };
        var method = !wire.Nullable ? "Required" : wire.IsStruct ? "OptionalStruct" : "Optional";
        var read = $"{from}.{method}<{wire.Type}>({name}, {Reader(wire, owner)})";
        return wire.Default is null ? read : $"{from}.Has({name}) ? {read} : {wire.Default}";
    }

    /// <param name="owner">The type whose property is read, or whose property holds the list that this is an item of.</param>
    private static string Reader(WireModel wire, string owner)
    {
        const string Readers = "global::Ryoiki.AspNetCore.WireReaders";
        return wire.Kind switch
        {
            WireKind.Id => $"{Readers}.Id<{wire.Type}>",
            WireKind.Value => $"{Readers}.Value<{wire.Type}, {wire.Primitive}>",
            WireKind.Scalar => $"{Readers}.Scalar<{wire.Type}>",
            WireKind.List => $"{Readers}.List<{wire.Children[0].Type}>({Reader(wire.Children[0], owner)})",
            WireKind.Collection => $"{Readers}.Collection<{wire.Children[0].Type}, {wire.Type}>({Reader(wire.Children[0], owner)}, static items => [.. items])",
            WireKind.NonEmpty => $"{Readers}.NonEmpty<{wire.Children[0].Type}>({Reader(wire.Children[0], owner)})",
            WireKind.Object => Object(),
            _ => $"{Readers}.Json<{owner}, {wire.Type}>({wire.Name.Literal()})",
        };

        string Object()
        {
            var values = string.Concat(wire.Children.Select((child, i) => $"var value{i} = {Read(child, wire.Type)}; "));
            var arguments = string.Join(", ", wire.Children.Select((_, i) => $"value{i}"));
            return $"{Readers}.Object<{wire.Type}>(static reader => {{ {values}return reader.IsValid ? new {wire.Type}({arguments}) : null; }})";
        }
    }

    /// <summary>Everything between the message and <c>Handle</c>.</summary>
    private static void Prepare(
        CodeWriter code, HandlerModel model, ModuleContext module, System.Func<string, string> fail, IEnumerable<PolicyModel> policies)
    {
        foreach (var argument in model.Arguments.Where(argument => argument.Load is not null))
        {
            Load(code, argument, argument.Load!, module, fail);
        }

        Policies(code, policies);

        // After the policies, because the answer says something about the aggregate.
        foreach (var argument in model.Arguments.Where(argument => argument.Load?.Version is not null))
        {
            var load = argument.Load!;
            ReturnIfFailed(
                code, $"global::Ryoiki.FeatureRuntime.CheckVersion({Store(load.Aggregate, load.IdType)}, loaded_{argument.Name}, {load.Version}, {(load.IsOptional ? "true" : "false")}{(load.IsPrecondition ? ", isPrecondition: true" : "")})",
                $"outdated_{argument.Name}", fail);
        }
    }

    private static void Body(
        CodeWriter code, HandlerModel model, ModuleContext module, bool commits, System.Func<string, string> fail,
        IEnumerable<PolicyModel> policies)
    {
        Prepare(code, model, module, fail, policies);
        var holdsJobs = model.Outcome == Outcome.Decisions && model.Arguments.Any(argument => argument.Kind == ArgumentKind.JobScheduler);
        if (holdsJobs)
        {
            code.Line("var queued = new global::Ryoiki.QueuedJobs();");
        }

        var values = model.Arguments.Select(argument =>
            holdsJobs && argument.Kind == ArgumentKind.JobScheduler ? "queued" : Value(argument, module));
        var call = $"{(model.IsAsync ? "await " : "")}{model.Type.FullName}.Handle({string.Join(", ", values)})";
        code.Line(model.Outcome == Outcome.Nothing ? $"{call};" : $"var outcome = {call};");

        switch (model.Outcome)
        {
            case Outcome.Result:
            case Outcome.ResultOfValue:
                ReturnIfFailed(code, "outcome", "error", fail);
                break;
            case Outcome.Decision:
                Stage(code, model, fail);
                break;
            case Outcome.Decisions:
                code.Line($"await global::Ryoiki.FeatureRuntime.{(model.Decided[0].IsRemoved ? "RemoveEach" : "CommitEach")}(");
                var loaded = model.Arguments.Where(argument => argument.Load?.Aggregate == model.Decided[0].Aggregate).Select(argument => $".. loaded_{argument.Name}");
                code.Line($"    {Store(model.Decided[0].Aggregate, model.Decided[0].IdType)}, {UnitOfWork(module)}, outcome, [{string.Join(", ", loaded)}],");
                code.Line($"    {Resolve("global::Microsoft.Extensions.Logging.ILoggerFactory")}, cancellationToken);");
                if (holdsJobs)
                {
                    code.Line($"queued.MoveTo({JobScheduler(module)});");
                }

                break;
        }

        // A list of decisions has already been committed, one by one.
        if (commits && model.Outcome != Outcome.Decisions)
        {
            Guards(code, model, fail);
        }
    }

    /// <summary>Stages one decision or a tuple of them. If any is rejected, the caller discards what was staged before it.</summary>
    private static void Stage(CodeWriter code, HandlerModel model, System.Func<string, string> fail)
    {
        for (var i = 0; i < model.Decided.Count; i++)
        {
            var (decided, suffix) = (model.Decided[i], Suffix(model, i));
            var (store, outcome) = (Store(decided.Aggregate, decided.IdType), $"outcome{(suffix.Length > 0 ? $".Item{suffix}" : "")}");
            var verb = decided.IsRemoved ? "Remove" : "Save";
            code.Line($"var staged{suffix} = {(decided.IsMany ? $"global::Ryoiki.FeatureRuntime.{verb}All({store}, {outcome})" : $"{store}.{verb}({outcome})")};");
            ReturnIfFailed(code, $"staged{suffix}", $"error{suffix}", fail);
            code.Line($"staged{suffix}.TryGetValue(out {(decided.IsMany ? $"global::System.Collections.Generic.IReadOnlyList<{decided.State}>" : decided.State)}? state{suffix});");

            // Both would start from the same state, so the later one would undo the earlier.
            for (var j = 0; j < i; j++)
            {
                if (model.Decided[j].Aggregate == decided.Aggregate && (decided.IsMany || decided.IsRemoved || model.Decided[j].IsMany || model.Decided[j].IsRemoved))
                {
                    ReturnIfFailed(
                        code, $"global::Ryoiki.FeatureRuntime.CheckDistinct<{decided.Aggregate}, {decided.IdType}>([{States(j)}, {States(i)}])",
                        $"twice{suffix}_{Suffix(model, j)}", fail);
                }
                else if (model.Decided[j].Aggregate == decided.Aggregate)
                {
                    using (code.Block($"if (state{Suffix(model, j)}!.Id == state{suffix}!.Id)"))
                    {
                        var name = decided.Aggregate.Substring(decided.Aggregate.LastIndexOfAny(['.', ':']) + 1);
                        code.Line($"return {fail($"new global::Ryoiki.Error.Conflict({$"The same {name} cannot be changed twice at once.".Literal()})")};");
                    }
                }
            }
        }

        string States(int index) => (model.Decided[index], $"state{Suffix(model, index)}!") switch
        {
            ({ IsMany: true, IsRemoved: true }, var states) => $".. global::System.Linq.Enumerable.Select({states}, removed => removed.State)",
            ({ IsMany: true }, var states) => $".. {states}",
            ({ IsRemoved: true }, var state) => $"{state}.State",
            (_, var state) => state,
        };
    }

    private static string Suffix(HandlerModel model, int index) =>
        model.Decided.Count == 1 ? "" : (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What was decided rests on everything that was loaded, so all of it must still be true at the commit.</summary>
    private static void Guards(CodeWriter code, HandlerModel model, System.Func<string, string> fail)
    {
        foreach (var argument in model.Arguments.Where(argument => argument.Load is not null))
        {
            var store = Store(argument.Load!.Aggregate, argument.Load.IdType);
            if (argument.Load.IsOptional)
            {
                using (code.Block($"if (loaded_{argument.Name} is not null)"))
                {
                    ReturnIfFailed(code, $"{store}.Guard(loaded_{argument.Name})", $"stale_{argument.Name}", fail);
                }

                continue;
            }

            if (!argument.Load.IsList)
            {
                ReturnIfFailed(code, $"{store}.Guard(loaded_{argument.Name}!)", $"stale_{argument.Name}", fail);
                continue;
            }

            using (code.Block($"foreach (var item in loaded_{argument.Name})"))
            {
                ReturnIfFailed(code, $"{store}.Guard(item)", $"stale_{argument.Name}", fail);
            }
        }
    }

    private static void Load(
        CodeWriter code, ArgumentModel argument, LoadModel load, ModuleContext module, System.Func<string, string> fail)
    {
        var store = Store(load.Aggregate, load.IdType);
        var by = load.Expression
            ?? $"{load.Builder}({string.Join(", ", load.BuilderArguments.Select(value => Value(value, module)))})";
        if (load.IsList)
        {
            code.Line($"var loaded_{argument.Name} = await {store}.List<{load.State}>({by}, {load.Max}, cancellationToken);").Line();
            return;
        }

        code.Line($"var found_{argument.Name} = await {store}.{(load.ById ? "Load" : "Find")}<{load.State}>({by}, cancellationToken);");
        ReturnIfFailed(code, $"found_{argument.Name}", $"missing_{argument.Name}", fail, load.IsOptional ? "global::Ryoiki.Error.NotFound" : null);
        code.Line($"found_{argument.Name}.TryGetValue(out {load.State}? loaded_{argument.Name});").Line();
    }

    private static void Policies(CodeWriter code, IEnumerable<PolicyModel> policies)
    {
        foreach (var policy in policies)
        {
            var arguments = policy.Scope switch
            {
                PolicyScope.User => "",
                PolicyScope.Message => "message, ",
                _ => $"message, loaded_{policy.Argument}!, ",
            };
            using (code.Block($"if (!await (({policy.Contract}){Resolve(policy.Type)}).Allows({Resolve("global::Ryoiki.ICurrentUser")}, {arguments}cancellationToken))"))
            {
                code.Line("return new global::Ryoiki.Error.Forbidden();");
            }

            code.Line();
        }
    }

    /// <param name="except">An error that is no reason to stop.</param>
    private static void ReturnIfFailed(CodeWriter code, string result, string error, System.Func<string, string> fail, string? except = null)
    {
        using (code.Block($"if ({result}.TryGetValue(out global::Ryoiki.Error? {error}){(except is null ? "" : $" && {error} is not {except}")})"))
        {
            code.Line($"return {fail(error)};");
        }
    }

    private static string Value(ArgumentModel argument, ModuleContext module) => argument.Kind switch
    {
        ArgumentKind.Message => "message",
        ArgumentKind.Token => "cancellationToken",
        ArgumentKind.Loaded => $"loaded_{argument.Name}{(argument.Load!.IsList || argument.Load.IsOptional ? "" : "!")}",
        ArgumentKind.JobScheduler => JobScheduler(module),
        ArgumentKind.UnitOfWork => UnitOfWork(module),
        _ => Resolve(argument.Type),
    };

    private static string Once(ModuleContext module, string run, bool isWrapped) => module.Database is null
        ? isWrapped ? $"return Wrap(() => {run})();" : $"return {run};"
        : $"return global::Ryoiki.EntityFrameworkCore.Inbox.Once({Resolve(module.Database.FullName)}, envelope, handler, {Resolve("global::System.TimeProvider")}, () => {run}, cancellationToken{(isWrapped ? ", Wrap" : "")});";

    private static string JobScheduler(ModuleContext module) =>
        $"{KeyedDi}.GetRequiredKeyedService<global::Ryoiki.IJobScheduler>(services, {module.Name.Literal()})";

    private static string UnitOfWork(ModuleContext module) =>
        $"{KeyedDi}.GetRequiredKeyedService<global::Ryoiki.IUnitOfWork>(services, {module.Name.Literal()})";

    private static string Store(string aggregate, string id) => Resolve($"global::Ryoiki.IAggregateStore<{aggregate}, {id}>");

    private static string Resolve(string type) => $"{Di}.GetRequiredService<{type}>(services)";

    private static string CamelCase(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
}
