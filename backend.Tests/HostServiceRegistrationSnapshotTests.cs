using System.Diagnostics;
using System.Reflection;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Tests;

[CollectionDefinition("Host service registration snapshot", DisableParallelization = true)]
public sealed class HostServiceRegistrationSnapshotCollection
{
}

[Collection("Host service registration snapshot")]
[Trait("Category", "Guard")]
public sealed class HostServiceRegistrationSnapshotTests
{
    [Theory]
    [InlineData("local")]
    [InlineData("public-demo-readonly")]
    public void BuiltHost_MatchesBaseline(string securityProfile)
    {
        var previousLogger = Serilog.Log.Logger;
        using var workspace = new TempWorkspace("studio-registration");
        try
        {
            using var observer = new HostBuildObserver();
            using var subscription = DiagnosticListener.AllListeners.Subscribe(observer);
            string[] arguments =
            [
                "--environment=Production",
                $"--contentRoot={workspace.Path}",
                $"--TaskRepository={workspace.Combine("workspace")}",
                $"--Logging:BackendFile:LogDirectory={workspace.Path}",
                $"--Security:Profile={securityProfile}",
                "--Startup:HostedServices=true",
                "--OrchestratorApi:Profile=monolith",
            ];

            var failure = Assert.Throws<TargetInvocationException>(() =>
                typeof(Program).Assembly.EntryPoint!.Invoke(null, [arguments]));
            Assert.IsType<HostCapturedException>(failure.InnerException);
            var baselineFile = $"backend.Tests/Fixtures/host-registrations/{securityProfile}.txt";
            var baselinePath = Path.Combine(RepositoryRoot.Find(), baselineFile);
            Assert.NotNull(observer.Registrations);
            if (Environment.GetEnvironmentVariable("HOST_REGISTRATION_SNAPSHOT_CAPTURE") == "1")
            {
                File.WriteAllLines(baselinePath, observer.Registrations);
                return;
            }

            var baseline = File.ReadAllLines(baselinePath);
            var refresh = $"Baseline file: {baselineFile}\n"
                + $"For an intentional registration change, rerun {nameof(HostServiceRegistrationSnapshotTests)} "
                + "with HOST_REGISTRATION_SNAPSHOT_CAPTURE=1 and review both fixture diffs.";
            Assert.True(baseline.Length == observer.Registrations.Length,
                $"Snapshot row count differs. Expected {baseline.Length}, actual {observer.Registrations.Length}.\n{refresh}");
            for (var index = 0; index < baseline.Length; index++)
            {
                Assert.True(baseline[index] == observer.Registrations[index],
                    $"Snapshot row {index + 1} differs.\nExpected: {baseline[index]}\nActual:   {observer.Registrations[index]}\n{refresh}");
            }
        }
        finally
        {
            Serilog.Log.Logger = previousLogger;
        }
    }

    private static string[] Inventory(IServiceCollection services)
        // Resolution order matters within each service type, including every IHostedService.
        => services.GroupBy(service => TypeName(service.ServiceType), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .SelectMany(group => group.Select(Describe))
            .ToArray();

    private static string Describe(ServiceDescriptor service)
    {
        var implementation = service.IsKeyedService
            ? service.KeyedImplementationType ?? service.KeyedImplementationInstance?.GetType()
            : service.ImplementationType ?? service.ImplementationInstance?.GetType();
        var factory = service.IsKeyedService
            ? service.KeyedImplementationFactory?.Method
            : service.ImplementationFactory?.Method;
        var target = factory is null ? TypeName(implementation!) : $"factory -> {TypeName(factory.ReturnType)}";
        var key = service.IsKeyedService ? $" [key: {service.ServiceKey}]" : "";
        return $"{TypeName(service.ServiceType)}{key} | {service.Lifetime} | {target}";
    }

    private static string TypeName(Type type)
        => type.IsConstructedGenericType
            ? $"{type.GetGenericTypeDefinition().FullName}<{string.Join(", ", type.GenericTypeArguments.Select(TypeName))}>"
            : type.FullName ?? type.Name;

    private sealed class HostBuildObserver : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private IDisposable? _subscription;

        public string[]? Registrations { get; private set; }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.Extensions.Hosting")
                _subscription = listener.Subscribe(this);
        }

        public void OnNext(KeyValuePair<string, object?> notification)
        {
            if (notification is { Key: "HostBuilding", Value: IHostBuilder builder })
                builder.ConfigureContainer<IServiceCollection>((_, services) => Registrations = Inventory(services));

            // Allow the real provider to build, then stop before application startup
            // can resolve hosted services or start any listeners or workers.
            if (notification is { Key: "HostBuilt", Value: IHost host })
            {
                host.Dispose();
                throw new HostCapturedException();
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
        public void Dispose() => _subscription?.Dispose();
    }

    private sealed class HostCapturedException : Exception;
}
