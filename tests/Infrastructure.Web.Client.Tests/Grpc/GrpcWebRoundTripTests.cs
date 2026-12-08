using System.Runtime.Serialization;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Norse.Abstractions.Contracts;
using Norse.Infrastructure.Web.Client.Grpc;
using Norse.Infrastructure.Web.Grpc;
using Norse.Infrastructure.Web.Server.Mediator.Grpc;
using Norse.Primitives;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Configuration;
using ProtoBuf.Grpc.Server;
using ProtoBuf.Meta;

namespace Norse.Infrastructure.Web.Client.Tests.Grpc;

/// <summary>
///     The wire shapes every other test in this folder hand-assembles, produced by the real
///     <c>Grpc.AspNetCore.Server</c> + <c>Grpc.AspNetCore.Web</c> stack instead. That gap is what let a
///     <c>Failed(Problem)</c> decode as <see cref="ErrorCategory.Fault" /> on a live browser while every
///     hand-assembled unit test stayed green: the client's trailers-only branch was exercised only
///     against a response nobody had checked against a real server's bytes.
/// </summary>
[Collection(nameof(GrpcWebRoundTripTests))]
[CollectionDefinition(nameof(GrpcWebRoundTripTests), DisableParallelization = true)]
public sealed class GrpcWebRoundTripTests
{
	// The same shape the generated AddNorseGrpcClients/MapNorseGrpcServices wiring emits, guard and all.
	static void RegisterSurrogates() =>
		RuntimeTypeModel.Default.EnsureRegistered(typeof(GrpcWebRoundTripTests),
			static () =>
			{
				var model = RuntimeTypeModel.Default;
				IdentifierSerializers.Register(model);
				if (!model.IsDefined(typeof(Outcome<ProbeResponse>)))
					model.Add(typeof(Outcome<ProbeResponse>), applyDefaultBehaviour: false)
						.SetSurrogate(typeof(ProbeResponse));
			});

	static WebApplication BuildHost()
	{
		RegisterSurrogates();
		var builder = WebApplication.CreateSlimBuilder();
		// Kestrel/routing/gRPC request logging would otherwise bury the test runner's own output.
		builder.Logging.ClearProviders();
		builder.WebHost.UseTestServer();
		builder.Services.AddCodeFirstGrpc();
		var app = builder.Build();
		app.UseGrpcWeb();
		app.MapGrpcService<ProbeService>().EnableGrpcWeb();
		return app;
	}

	// The client half of the production chain: Yggdrasil's WASM host builds exactly this — a
	// GrpcChannel over GrpcWebHandler, wrapped by OutcomeClientInterceptor, handed to
	// protobuf-net.Grpc's proxy factory (see the generated AddNorseGrpcClients).
	static GrpcChannel CreateChannel(WebApplication app) =>
		GrpcChannel.ForAddress(
			"http://localhost",
			new GrpcChannelOptions
			{
				HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, app.GetTestServer().CreateHandler())
			});

	static IProbeService CreateClient(GrpcChannel channel) =>
		channel.CreateCallInvoker().Intercept(new OutcomeClientInterceptor()).CreateGrpcService<IProbeService>();

	[Fact]
	async Task A_successful_outcome_decodes_over_the_real_grpc_web_stack()
	{
		await using var app = BuildHost();
		await app.StartAsync(TestContext.Current.CancellationToken);
		using var channel = CreateChannel(app);

		var outcome = await CreateClient(channel).SucceedAsync(
			new ProbeRequest(),
			new CallContext(new CallOptions(cancellationToken: TestContext.Current.CancellationToken)));

		outcome.TryGetValue(out Success<ProbeResponse> success).ShouldBeTrue();
		success.Value.Value.ShouldBe("ok");
	}

	[Fact]
	async Task A_failed_outcome_decodes_over_the_real_grpc_web_stack()
	{
		await using var app = BuildHost();
		await app.StartAsync(TestContext.Current.CancellationToken);
		using var channel = CreateChannel(app);

		var outcome = await CreateClient(channel).FailAsync(
			new ProbeRequest(),
			new CallContext(new CallOptions(cancellationToken: TestContext.Current.CancellationToken)));

		// InvalidCredentials is a silent category (TransportDispositions.For -- Task 8's reprojection):
		// the server sends Unauthenticated with no grpc-status-details-bin trailer at all, so this proves
		// the collapse end to end, over the real ASP.NET Core gRPC-Web stack, not just a hand-built
		// fixture -- InvalidCredentials decodes as Unauthorized and is indistinguishable from it, on
		// purpose (see SilentCategoryTests / TrailerlessDecodeTests).
		outcome.TryGetValue(out Failed failed).ShouldBeTrue();
		failed.Problem.Category.ShouldBe(ErrorCategory.Unauthorized);
	}

	// ProtoBuf.Grpc.Configuration.Service, not System.ServiceModel.ServiceContract: protobuf-net.Grpc's
	// ServiceBinder treats the two identically, and this one needs no extra package reference.
	[Service("norse.probe.v1.ProbeService")]
	// PBN2008: the analyzer can't see RegisterSurrogates()'s runtime RuntimeTypeModel.Add/SetSurrogate call
	// (the same pattern the generated AddNorseGrpcClients/MapNorseGrpcServices wiring relies on), so it
	// can't statically confirm Outcome<ProbeResponse> marshals — proving that it does is this file's entire
	// point, verified below by the round-trip itself, not by the analyzer.
#pragma warning disable PBN2008
	public interface IProbeService
	{
		Task<Outcome<ProbeResponse>> SucceedAsync(ProbeRequest request, CallContext context = default);

		Task<Outcome<ProbeResponse>> FailAsync(ProbeRequest request, CallContext context = default);
	}
#pragma warning restore PBN2008

	[DataContract]
	public sealed class ProbeRequest
	{
	}

	[DataContract]
	public sealed class ProbeResponse
	{
		[DataMember(Order = 1)] public string Value { get; set; } = string.Empty;
	}

	sealed class ProbeService : IProbeService
	{
		public Task<Outcome<ProbeResponse>> SucceedAsync(ProbeRequest request, CallContext context = default) =>
			Task.FromResult(Outcome<ProbeResponse>.Ok(new ProbeResponse { Value = "ok" }));

		// Mirrors OutcomeServerInterceptor exactly — that type is internal to
		// Infrastructure.Web.Server, whose IVT grant names Infrastructure.Web.Server.Tests, not this
		// assembly. The behavior under test is the wire encoding it produces, which is identical.
		public Task<Outcome<ProbeResponse>> FailAsync(ProbeRequest request, CallContext context = default)
		{
			var outcome = Outcome<ProbeResponse>.Err(ErrorCategory.InvalidCredentials);
			return outcome is Failed(var problem) ?
				throw problem.ToRpcException() :
				Task.FromResult(outcome);
		}
	}
}
