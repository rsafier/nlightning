using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NLightning.Infrastructure.Bitcoin;

using Bootstrap;
using Builders;
using Builders.Interfaces;
using Crypto.Functions;
using Crypto.Musig2;
using Crypto.P521;
using Crypto.Shrincs;
using Domain.Bitcoin.Interfaces;
using Domain.Bitcoin.Wallet.Interfaces;
using Domain.Channels.KeyIndexes;
using Domain.Crypto.Interfaces;
using Domain.Node.Fencing;
using Domain.Node.Interfaces;
using Domain.Node.Options;
using Domain.Offers.Interfaces;
using Domain.Onchain.Interfaces;
using Domain.Onchain.P2mr;
using Domain.Protocol.Interfaces;
using Domain.Protocol.Onion.Interfaces;
using Gossip;
using Infrastructure.Crypto.Interfaces;
using InteractiveTx;
using Offers;
using Onion;
using Onion.OnionMessages;
using Onion.RouteBlinding;
using Onion.Trampoline;
using P2mr;
using Services;
using Signers;
using Wallet;
using Wallet.Interfaces;
using Wallet.SilentPayments;

/// <summary>
/// Extension methods for setting up Bitcoin infrastructure services in an IServiceCollection.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// The experimental P2MR / post-quantum services (NL-1430, <c>docs/agents/P2MR_PQC_PLAN.md</c>): P-521 Schnorr,
    /// SHRINCS, the hybrid combiner and the P2MR spend builder. Pure library code with no dependency on the node;
    /// <see cref="AddBitcoinInfrastructure"/> registers them too.
    /// </summary>
    /// <remarks>
    /// The SHRINCS service signs statefully only through the one <see cref="IShrincsCounterStore"/> of the
    /// container. A host that wants stateful signatures registers its durable store <b>before</b> this call; without
    /// one, every stateful signature is refused (<see cref="UnconfiguredShrincsCounterStore"/>), which is the node's
    /// case until it has a database-backed store (NL-1438).
    /// </remarks>
    public static IServiceCollection AddP2mrServices(this IServiceCollection services)
    {
        services.TryAddSingleton<IShrincsCounterStore, UnconfiguredShrincsCounterStore>();
        services.TryAddSingleton<IP521SchnorrService, P521SchnorrService>();
        services.TryAddSingleton<IShrincsService, ShrincsService>();
        services.TryAddSingleton<IP2mrSigner, P2mrSigner>();
        services.TryAddSingleton<P2mrSpendBuilder>();
        return services;
    }

    /// <summary>
    /// Adds Bitcoin infrastructure services to the specified IServiceCollection.
    /// </summary>
    /// <param name="services">The IServiceCollection to add services to.</param>
    /// <returns>The same service collection so that multiple calls can be chained.</returns>
    public static IServiceCollection AddBitcoinInfrastructure(this IServiceCollection services)
    {
        services.AddSilentPaymentBitcoinServices();
        services.AddSingleton<Domain.Bitcoin.Wallet.Interfaces.IWalletHistoryGate, Wallet.WalletHistoryGate>();
        // Per node, never static: nodes hosted in one process must not wait on each other's wallet (NL-1387)
        services.AddSingleton<Wallet.WalletLocks>();
        services.AddOptions<KeyRing.KeyRingOptions>();
        services.AddSingleton<KeyRing.KeyRingService>();
        services.AddSingleton<KeyRing.SwapSigner>(sp => new KeyRing.SwapSigner(
            sp.GetRequiredService<KeyRing.KeyRingService>(), sp.GetRequiredService<IMusig2Service>(),
            sp.GetRequiredService<ISecp256K1Math>(), sp.GetRequiredService<IOptions<KeyRing.KeyRingOptions>>()));
        services.AddSingleton<Domain.Crypto.KeyRing.ISwapSigner>(sp => sp.GetRequiredService<KeyRing.SwapSigner>());
        services.AddSingleton<Wallet.Imports.ImportedTapscriptTracker>();
        services.AddSingleton<Domain.Crypto.KeyRing.IKeyRing>(sp => sp.GetRequiredService<KeyRing.KeyRingService>());

        // Register Singletons
        services.AddSingleton<IBitcoinChainService, BitcoinChainService>();
        services.AddSingleton<IBlockchainMonitor, BlockchainMonitorService>();

        // The monitor is also the broadcaster and the outpoint watcher (BOLT 5 plan O0; Domain ports)
        services.AddSingleton<IChainBroadcaster>(sp => sp.GetRequiredService<IBlockchainMonitor>());
        services.AddSingleton<IOutpointWatcher>(sp => sp.GetRequiredService<IBlockchainMonitor>());

        // Block times for the accounting channel report (NL-623)
        services.AddSingleton<IBlockTimeSource, ChainBlockTimeSource>();

        services.AddSingleton<IClosingTransactionBuilder, ClosingTransactionBuilder>();
        services.AddSingleton<ICommitmentKeyDerivationService, CommitmentKeyDerivationService>();
        services.AddSingleton<ICommitmentTransactionBuilder, CommitmentTransactionBuilder>();
        services.AddSingleton<IDustService, DustService>(); // needs IFeeService, registered by the host
        services.AddSingleton<IEcdh, Ecdh>();
        services.AddSingleton<IFailureOnionService, FailureOnionService>(); // needs IFailureMessageSerializer (Serialization)
        services.AddSingleton<IFundingOutputBuilder, FundingOutputBuilder>();
        services.AddSingleton<IFundingTransactionBuilder, FundingTransactionBuilder>();
        services.AddSingleton<IHtlcTransactionBuilder, HtlcTransactionBuilder>();
        services.AddSingleton<IKeyDerivationService, KeyDerivationService>();
        services.AddSingleton<IMusig2Service, Musig2Service>(); // BIP 327 MuSig2 (simple taproot channels, NL-877 T0)
        services.AddP2mrServices(); // experimental post-quantum library code, used by nothing in the node (NL-1430)
        services.AddSingleton<IPerCommitmentSecretVerifier, PerCommitmentSecretVerifier>();
        services.AddSingleton<ISecp256K1Math, Secp256K1Math>();
        services.AddSingleton<ISphinxService, SphinxService>();

        // BOLT 4 attributable failures and hold times (onion M3b); the switch uses it when OptionAttributionData is advertised
        services.AddOnionAttributionServices();

        // BOLT 4 route blinding (onion M5); the switch reads blinded payloads when OptionRouteBlinding is advertised
        services.AddRouteBlindingServices();

        // BOLT 4 onion messages (wave M6 OM1): message paths, the packet builder and the receive-side unwrapper
        services.AddOnionMessageCryptoServices();

        // BOLT 4 trampoline onion and its failure layers (BOLTs PR 836, NL-875 lane TR1)
        services.AddTrampolineOnionServices();

        // BOLT 7 gossip signature verification and the funding output lookup of channel announcements (G0-T3, G2-T2)
        services.AddGossipBitcoinServices();

        // BOLT 2 interactive transaction construction (splicing plan IT2): prevtx inspector, builder, wallet prevtx source
        services.AddInteractiveTxBitcoinServices();

        // Every new channel key index goes through the one gate, held while a channel restore runs (NL-1392)
        services.TryAddSingleton<IChannelKeyIndexGate, ChannelKeyIndexGate>();

        // The signer holds the node's secrets; ISecureKeyManager is registered by the host
        services.AddSingleton<ILightningSigner>(sp =>
        {
            var fundingOutputBuilder = sp.GetRequiredService<IFundingOutputBuilder>();
            var keyDerivationService = sp.GetRequiredService<IKeyDerivationService>();
            var logger = sp.GetRequiredService<ILogger<LocalLightningSigner>>();
            var nodeOptions = sp.GetRequiredService<IOptions<NodeOptions>>().Value;
            var secureKeyManager = sp.GetRequiredService<ISecureKeyManager>();
            var utxoMemoryRepository = sp.GetRequiredService<IUtxoMemoryRepository>();
            return new LocalLightningSigner(fundingOutputBuilder, keyDerivationService, logger, nodeOptions,
                                            secureKeyManager, utxoMemoryRepository,
                                            sp.GetService<IChannelSigningInfoSource>(),
                                            sp.GetService<IChannelSignerGuardStore>(),
                                            sp.GetService<INodeWriteFence>(),
                                            sp.GetService<IChannelKeyIndexStore>(),
                                            sp.GetService<IChannelKeyIndexGate>());
        });

        // BOLT 12 BIP-340 signatures; the keys stay in ILightningSigner (BOLT 12 plan B1)
        services.AddSingleton<IBolt12Signer, Bolt12Signer>();

        // Fee inputs for CPFP and anchor HTLC transactions (BOLT 5 plan O7-T1)
        services.AddSingleton<IWalletMempoolCatalog, WalletMempoolCatalog>();
        services.AddSingleton<IFeeInputSelector, FeeInputSelector>();

        // The wallet reserve of anchors channels and the channel funding selection that keeps it (NL-379, NL-385)
        services.AddSingleton<IAnchorReserveService, AnchorReserveService>();

        // BOLT 10 DNS seed client (NL-113), over IDnsRecordLookup (AddInfrastructureServices); PeerBootstrapService
        // is its only user and does nothing unless Node:Bootstrap:Enabled
        services.AddSingleton<IDnsSeedClient, DnsSeedClient>();

        // Register Scoped Services
        services.AddScoped<IBitcoinWalletService, BitcoinWalletService>();
        services.AddScoped<WalletAccountService>();

        return services;
    }
}