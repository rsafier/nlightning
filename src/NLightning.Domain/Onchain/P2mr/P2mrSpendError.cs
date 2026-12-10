namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// Why a P2MR spend, or one signature of it, is invalid. The values follow the script errors of the SHRINCSNET
/// Bitcoin Core fork (<c>script_error.h</c>), so a vector's expected error maps to one value.
/// </summary>
public enum P2mrSpendError
{
    None = 0,

    /// <summary>The spent output is not <c>OP_2 &lt;32 bytes&gt;</c>.</summary>
    NotP2mr,
    WitnessEmpty,

    /// <summary>Fewer than two witness elements, or the script and control block do not hash to the program.</summary>
    WitnessProgramMismatch,
    ControlBlockSize,

    /// <summary>The lowest bit of the control block's first byte is not set.</summary>
    ControlBit,

    /// <summary>The ECC leaf version after the Tripwire.</summary>
    EccDisabled,
    PushSize,
    StackSize,
    BadOpcode,
    InvalidStackOperation,
    ScriptNumber,
    Verify,
    EqualVerify,
    CheckSigVerify,
    CheckMultisig,
    EvalFalse,
    CleanStack,
    ValidationWeight,

    /// <summary>A negative operand of <c>OP_CHECKLOCKTIMEVERIFY</c> or <c>OP_CHECKSEQUENCEVERIFY</c>.</summary>
    NegativeLockTime,

    /// <summary>The transaction's locktime or the input's sequence does not satisfy the script's lock.</summary>
    UnsatisfiedLockTime,
    EmptyPubKey,

    /// <summary>A public key of a known type with the wrong size.</summary>
    PubKeySize,

    /// <summary>A signature whose size no signature of that key type has.</summary>
    SignatureSize,
    HashType,
    Secp256K1Signature,
    P521Signature,
    ShrincsSignature,

    /// <summary>Standardness only: a push or a number that is not minimally encoded (MINIMALDATA).</summary>
    MinimalData,

    /// <summary>Standardness only: an unknown public key type.</summary>
    DiscourageUpgradablePubKeyType,

    /// <summary>Standardness only: an <c>OP_SUCCESSx</c>.</summary>
    DiscourageOpSuccess,

    /// <summary>Standardness only: an unknown leaf version.</summary>
    DiscourageUpgradableLeafVersion,

    /// <summary>Standardness only: a tree of a single leaf (anyone can spend).</summary>
    DiscourageDepthZero,

    /// <summary>An opcode this verifier does not implement (it covers the wallet's templates, not all of tapscript).</summary>
    UnsupportedOpcode
}