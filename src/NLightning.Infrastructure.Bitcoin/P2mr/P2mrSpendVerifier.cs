using System.Security.Cryptography;
using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.P2mr;

using Domain.Onchain.P2mr;

/// <summary>
/// Checks a P2MR spend the way the SHRINCSNET consensus code does (<c>VerifyWitnessProgram</c>,
/// <c>EvalChecksigP2MR</c>, <c>CheckP2MRSignature</c>): witness layout, control block, Merkle root, then the script
/// under its leaf version. The wallet runs it on its own transactions before broadcasting them (NL-1433).
/// </summary>
/// <remarks>
/// The script interpreter covers the opcodes of the wallet's templates and of the consensus test vectors (pushes,
/// small numbers, <c>OP_DROP</c>, <c>OP_DUP</c>, <c>OP_VERIFY</c>, <c>OP_EQUAL(VERIFY)</c>, <c>OP_NOT</c>,
/// <c>OP_NUMEQUAL</c>, <c>OP_SIZE</c>, <c>OP_SHA256</c>, <c>OP_CHECKLOCKTIMEVERIFY</c>,
/// <c>OP_CHECKSEQUENCEVERIFY</c> and the signature opcodes), not all of tapscript: any other opcode is
/// <see cref="P2mrSpendError.UnsupportedOpcode"/>, never a pass. It is not a consensus implementation. The relay
/// policy mode also applies MINIMALDATA (pushes and numbers); <c>OP_IF</c> and <c>OP_NOTIF</c> are not implemented,
/// so there is nothing for MINIMALIF to check.
/// </remarks>
internal sealed class P2mrSpendVerifier
{
    private const int MaxStackSize = 1000;
    private const int ValidationWeightOffset = 50;
    private const int ValidationWeightPerSigOp = 50;
    private const int MaxScriptNumLen = 4;

    private const byte OpPushData1 = 0x4c;
    private const byte OpPushData2 = 0x4d;
    private const byte OpPushData4 = 0x4e;
    private const byte Op1Negate = 0x4f;
    private const byte Op1 = 0x51;
    private const byte Op16 = 0x60;
    private const byte OpVerify = 0x69;
    private const byte OpDrop = 0x75;
    private const byte OpDup = 0x76;
    private const byte OpSize = 0x82;
    private const byte OpEqual = 0x87;
    private const byte OpEqualVerify = 0x88;
    private const byte OpNot = 0x91;
    private const byte OpNumEqual = 0x9c;
    private const byte OpSha256 = 0xa8;
    private const byte OpCheckSig = 0xac;
    private const byte OpCheckLockTimeVerify = 0xb1;
    private const byte OpCheckSequenceVerify = 0xb2;
    private const int MaxLockTimeNumLen = 5;
    private const long LockTimeThreshold = 500_000_000;
    private const uint SequenceFinal = 0xffffffff;
    private const uint SequenceDisableFlag = 1u << 31;
    private const uint SequenceTypeFlag = 1u << 22;
    private const uint SequenceMask = 0x0000ffff;
    private const byte OpCheckSigVerify = 0xad;
    private const byte OpCheckMultisig = 0xae;
    private const byte OpCheckMultisigVerify = 0xaf;
    private const byte OpCheckSigAdd = 0xba;

    private readonly IP2mrSigner _signer;

    public P2mrSpendVerifier(IP2mrSigner signer)
    {
        _signer = signer;
    }

    /// <summary>
    /// Checks the witness of input <paramref name="inputIndex"/> against the P2MR output it spends.
    /// </summary>
    /// <param name="transaction">The spending transaction, with its witness.</param>
    /// <param name="inputIndex">The input to check.</param>
    /// <param name="spentOutputs">The outputs spent by every input, in input order.</param>
    /// <param name="standard">
    /// Also apply the relay policy the script flags carry: unknown leaf versions, single-leaf trees, unknown public
    /// key types and <c>OP_SUCCESSx</c> are refused.
    /// </param>
    /// <param name="eccDisabled">The Tripwire is tripped: the ECC leaf version is invalid.</param>
    public P2mrSpendError Verify(Transaction transaction, int inputIndex, IReadOnlyList<TxOut> spentOutputs,
                                 bool standard = true, bool eccDisabled = false)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(spentOutputs);
        if (!P2mrScripts.TryGetMerkleRoot(spentOutputs[inputIndex].ScriptPubKey.ToBytes(), out var program))
            return P2mrSpendError.NotP2mr;

        var stack = transaction.Inputs[inputIndex].WitScript.Pushes.Select(p => p.ToArray()).ToList();
        var witnessSize = CompactSize(stack.Count).Length + stack.Sum(e => CompactSize(e.Length).Length + e.Length);
        if (stack.Count == 0)
            return P2mrSpendError.WitnessEmpty;
        if (stack.Count < 2)
            return P2mrSpendError.WitnessProgramMismatch;

        byte[] annex = [];
        if (stack[^1].Length > 0 && stack[^1][0] == P2mrConstants.AnnexTag)
        {
            // With an annex there are at least three elements.
            if (stack.Count == 2)
                return P2mrSpendError.WitnessProgramMismatch;

            annex = stack[^1];
            stack.RemoveAt(stack.Count - 1);
        }

        var control = stack[^1];
        var script = stack[^2];
        stack.RemoveRange(stack.Count - 2, 2);
        if (!P2mrMerkle.IsControlBlockSize(control.Length))
            return P2mrSpendError.ControlBlockSize;
        if ((control[0] & 1) == 0)
            return P2mrSpendError.ControlBit;
        if (!P2mrMerkle.RootFromControlBlock(script, control).AsSpan().SequenceEqual(program))
            return P2mrSpendError.WitnessProgramMismatch;

        if (control.Length == 1)
        {
            // A tree of a single leaf is not executed: anyone can spend it.
            return standard ? P2mrSpendError.DiscourageDepthZero : P2mrSpendError.None;
        }

        var leafVersion = (byte)(control[0] & P2mrConstants.LeafVersionMask);
        if (leafVersion is not (P2mrConstants.LeafVersionPqc or P2mrConstants.LeafVersionEcc))
            return standard ? P2mrSpendError.DiscourageUpgradableLeafVersion : P2mrSpendError.None;
        if (leafVersion == P2mrConstants.LeafVersionEcc && eccDisabled)
            return P2mrSpendError.EccDisabled;

        var leafHash = P2mrMerkle.LeafHash(leafVersion, script);
        var execution = new Execution(this, leafVersion, standard, witnessSize + ValidationWeightOffset,
                                      transaction.Version, transaction.LockTime.Value,
                                      transaction.Inputs[inputIndex].Sequence.Value,
                                      (hashType, keyVersion) => P2mrSignatureHash.Compute(
                                          transaction, inputIndex, spentOutputs, hashType, leafHash, keyVersion, annex));
        return execution.Run(script, stack);
    }

    internal static byte[] CompactSize(int value) => value switch
    {
        < 0xfd => [(byte)value],
        <= 0xffff => [0xfd, (byte)value, (byte)(value >> 8)],
        _ => [0xfe, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]
    };

    private static bool IsOpSuccess(byte opcode) => P2mrLeafPolicy.IsOpSuccess(opcode);

    /// <summary>Reads one opcode and its push data; false when the script ends inside a push.</summary>
    private static bool TryReadOp(ReadOnlySpan<byte> script, ref int position, out byte opcode, out byte[]? push)
    {
        opcode = script[position++];
        push = null;
        if (opcode > OpPushData4)
            return true;

        long length;
        switch (opcode)
        {
            case OpPushData1:
                if (script.Length - position < 1)
                    return false;
                length = script[position];
                position += 1;
                break;
            case OpPushData2:
                if (script.Length - position < 2)
                    return false;
                length = script[position] | (script[position + 1] << 8);
                position += 2;
                break;
            case OpPushData4:
                if (script.Length - position < 4)
                    return false;
                length = script[position] | ((long)script[position + 1] << 8) | ((long)script[position + 2] << 16)
                       | ((long)script[position + 3] << 24);
                position += 4;
                break;
            default:
                length = opcode;
                break;
        }

        if (script.Length - position < length)
            return false;

        push = script.Slice(position, (int)length).ToArray();
        position += (int)length;
        return true;
    }

    private static bool CastToBool(byte[] value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == 0)
                continue;

            // Negative zero is false.
            return i != value.Length - 1 || value[i] != 0x80;
        }

        return false;
    }

    private static bool TryReadNumber(byte[] value, out long number, int maxLength = MaxScriptNumLen)
    {
        number = 0;
        if (value.Length > maxLength)
            return false;
        if (value.Length == 0)
            return true;

        for (var i = 0; i < value.Length; i++)
            number |= (long)value[i] << (8 * i);
        if ((value[^1] & 0x80) != 0)
            number = -(number & ~(0x80L << (8 * (value.Length - 1))));

        return true;
    }

    private static byte[] WriteNumber(long number)
    {
        if (number == 0)
            return [];

        var negative = number < 0;
        var absolute = (ulong)Math.Abs(number);
        var bytes = new List<byte>();
        while (absolute != 0)
        {
            bytes.Add((byte)(absolute & 0xff));
            absolute >>= 8;
        }

        if ((bytes[^1] & 0x80) != 0)
            bytes.Add((byte)(negative ? 0x80 : 0));
        else if (negative)
            bytes[^1] |= 0x80;

        return bytes.ToArray();
    }

    private sealed class Execution
    {
        private readonly P2mrSpendVerifier _verifier;
        private readonly byte _leafVersion;
        private readonly bool _standard;
        private readonly Func<byte, byte, byte[]?> _sighash;
        private readonly int _maxElementLen;
        private readonly uint _transactionVersion;
        private readonly uint _lockTime;
        private readonly uint _sequence;
        private long _validationWeightLeft;

        public Execution(P2mrSpendVerifier verifier, byte leafVersion, bool standard, long validationWeight,
                         uint transactionVersion, uint lockTime, uint sequence, Func<byte, byte, byte[]?> sighash)
        {
            _transactionVersion = transactionVersion;
            _lockTime = lockTime;
            _sequence = sequence;
            _verifier = verifier;
            _leafVersion = leafVersion;
            _standard = standard;
            _validationWeightLeft = validationWeight;
            _sighash = sighash;
            _maxElementLen = leafVersion == P2mrConstants.LeafVersionPqc
                                 ? P2mrConstants.MaxPqcScriptElementLen
                                 : P2mrConstants.MaxEccScriptElementLen;
        }

        public P2mrSpendError Run(byte[] script, List<byte[]> stack)
        {
            // OP_SUCCESSx anywhere makes the script valid without running it.
            for (var position = 0; position < script.Length;)
            {
                if (!TryReadOp(script, ref position, out var opcode, out _))
                    return P2mrSpendError.BadOpcode;
                if (IsOpSuccess(opcode))
                    return _standard ? P2mrSpendError.DiscourageOpSuccess : P2mrSpendError.None;
            }

            if (stack.Count > MaxStackSize)
                return P2mrSpendError.StackSize;
            if (stack.Any(e => e.Length > _maxElementLen))
                return P2mrSpendError.PushSize;

            for (var position = 0; position < script.Length;)
            {
                if (!TryReadOp(script, ref position, out var opcode, out var push))
                    return P2mrSpendError.BadOpcode;

                if (_standard && push is not null && !IsMinimalPush(opcode, push))
                    return P2mrSpendError.MinimalData;

                var error = push is not null ? Push(stack, push) : Execute(opcode, stack);
                if (error != P2mrSpendError.None)
                    return error;
                if (stack.Count > MaxStackSize)
                    return P2mrSpendError.StackSize;
            }

            if (stack.Count != 1)
                return P2mrSpendError.CleanStack;

            return CastToBool(stack[0]) ? P2mrSpendError.None : P2mrSpendError.EvalFalse;
        }

        private P2mrSpendError Push(List<byte[]> stack, byte[] push)
        {
            if (push.Length > _maxElementLen)
                return P2mrSpendError.PushSize;

            stack.Add(push);
            return P2mrSpendError.None;
        }

        private P2mrSpendError Execute(byte opcode, List<byte[]> stack)
        {
            switch (opcode)
            {
                case Op1Negate:
                    stack.Add(WriteNumber(-1));
                    return P2mrSpendError.None;
                case >= Op1 and <= Op16:
                    stack.Add(WriteNumber(opcode - Op1 + 1));
                    return P2mrSpendError.None;
                case OpVerify:
                    if (stack.Count < 1)
                        return P2mrSpendError.InvalidStackOperation;
                    if (!CastToBool(stack[^1]))
                        return P2mrSpendError.Verify;
                    stack.RemoveAt(stack.Count - 1);
                    return P2mrSpendError.None;
                case OpDrop:
                    if (stack.Count < 1)
                        return P2mrSpendError.InvalidStackOperation;
                    stack.RemoveAt(stack.Count - 1);
                    return P2mrSpendError.None;
                case OpDup:
                    if (stack.Count < 1)
                        return P2mrSpendError.InvalidStackOperation;
                    stack.Add(stack[^1]);
                    return P2mrSpendError.None;
                case OpSize:
                    if (stack.Count < 1)
                        return P2mrSpendError.InvalidStackOperation;
                    stack.Add(WriteNumber(stack[^1].Length));
                    return P2mrSpendError.None;
                case OpCheckLockTimeVerify:
                    return CheckLockTime(stack);
                case OpCheckSequenceVerify:
                    return CheckSequence(stack);
                case OpEqual or OpEqualVerify:
                    return Equal(opcode, stack);
                case OpNot:
                    return Not(stack);
                case OpNumEqual:
                    return NumEqual(stack);
                case OpSha256:
                    if (stack.Count < 1)
                        return P2mrSpendError.InvalidStackOperation;
                    stack[^1] = SHA256.HashData(stack[^1]);
                    return P2mrSpendError.None;
                case OpCheckSig or OpCheckSigVerify:
                    return CheckSigOp(opcode, stack);
                case OpCheckSigAdd:
                    return CheckSigAdd(stack);
                case OpCheckMultisig or OpCheckMultisigVerify:
                    return P2mrSpendError.CheckMultisig;
                default:
                    return P2mrSpendError.UnsupportedOpcode;
            }
        }

        /// <summary>A script number; under the relay policy it must be minimally encoded.</summary>
        private P2mrSpendError ReadNumber(byte[] value, out long number, int maxLength = MaxScriptNumLen)
        {
            if (!TryReadNumber(value, out number, maxLength))
                return P2mrSpendError.ScriptNumber;

            // Minimal: no trailing zero byte unless it carries the sign of a value whose top bit is set.
            var minimal = value.Length == 0 || (value[^1] & 0x7f) != 0 || (value.Length > 1 && (value[^2] & 0x80) != 0);
            return _standard && !minimal ? P2mrSpendError.MinimalData : P2mrSpendError.None;
        }

        /// <summary>MINIMALDATA for a push: the shortest opcode that can push those bytes.</summary>
        private static bool IsMinimalPush(byte opcode, byte[] push) => push.Length switch
        {
            0 => opcode == 0,
            1 when push[0] is >= 1 and <= 16 => false,
            1 when push[0] == 0x81 => false,
            <= 75 => opcode == push.Length,
            <= 255 => opcode == OpPushData1,
            <= 65535 => opcode == OpPushData2,
            _ => true
        };

        /// <summary>BIP 65: the operand stays on the stack.</summary>
        private P2mrSpendError CheckLockTime(List<byte[]> stack)
        {
            if (stack.Count < 1)
                return P2mrSpendError.InvalidStackOperation;
            if (ReadNumber(stack[^1], out var lockTime, MaxLockTimeNumLen) is not P2mrSpendError.None and var lockTimeError)
                return lockTimeError;
            if (lockTime < 0)
                return P2mrSpendError.NegativeLockTime;

            var sameKind = (_lockTime < LockTimeThreshold) == (lockTime < LockTimeThreshold);
            return sameKind && lockTime <= _lockTime && _sequence != SequenceFinal
                       ? P2mrSpendError.None
                       : P2mrSpendError.UnsatisfiedLockTime;
        }

        /// <summary>BIP 112: the operand stays on the stack.</summary>
        private P2mrSpendError CheckSequence(List<byte[]> stack)
        {
            if (stack.Count < 1)
                return P2mrSpendError.InvalidStackOperation;
            if (ReadNumber(stack[^1], out var sequence, MaxLockTimeNumLen) is not P2mrSpendError.None and var sequenceError)
                return sequenceError;
            if (sequence < 0)
                return P2mrSpendError.NegativeLockTime;
            if ((sequence & SequenceDisableFlag) != 0)
                return P2mrSpendError.None;
            if (_transactionVersion < 2 || (_sequence & SequenceDisableFlag) != 0)
                return P2mrSpendError.UnsatisfiedLockTime;

            const uint mask = SequenceTypeFlag | SequenceMask;
            var wanted = (uint)sequence & mask;
            var actual = _sequence & mask;
            var sameKind = (wanted < SequenceTypeFlag) == (actual < SequenceTypeFlag);
            return sameKind && wanted <= actual ? P2mrSpendError.None : P2mrSpendError.UnsatisfiedLockTime;
        }

        private static P2mrSpendError Equal(byte opcode, List<byte[]> stack)
        {
            if (stack.Count < 2)
                return P2mrSpendError.InvalidStackOperation;

            var equal = stack[^1].AsSpan().SequenceEqual(stack[^2]);
            stack.RemoveRange(stack.Count - 2, 2);
            if (opcode == OpEqual)
                stack.Add(equal ? [1] : []);
            else if (!equal)
                return P2mrSpendError.EqualVerify;

            return P2mrSpendError.None;
        }

        private P2mrSpendError Not(List<byte[]> stack)
        {
            if (stack.Count < 1)
                return P2mrSpendError.InvalidStackOperation;
            if (ReadNumber(stack[^1], out var number) is not P2mrSpendError.None and var numberError)
                return numberError;

            stack[^1] = number == 0 ? [1] : [];
            return P2mrSpendError.None;
        }

        private P2mrSpendError NumEqual(List<byte[]> stack)
        {
            if (stack.Count < 2)
                return P2mrSpendError.InvalidStackOperation;
            if (ReadNumber(stack[^1], out var b) is not P2mrSpendError.None and var rightError)
                return rightError;
            if (ReadNumber(stack[^2], out var a) is not P2mrSpendError.None and var leftError)
                return leftError;

            stack.RemoveRange(stack.Count - 2, 2);
            stack.Add(a == b ? [1] : []);
            return P2mrSpendError.None;
        }

        private P2mrSpendError CheckSigOp(byte opcode, List<byte[]> stack)
        {
            if (stack.Count < 2)
                return P2mrSpendError.InvalidStackOperation;

            var error = CheckSig(stack[^2], stack[^1], out var success);
            if (error != P2mrSpendError.None)
                return error;

            stack.RemoveRange(stack.Count - 2, 2);
            if (opcode == OpCheckSig)
                stack.Add(success ? [1] : []);
            else if (!success)
                return P2mrSpendError.CheckSigVerify;

            return P2mrSpendError.None;
        }

        /// <summary><c>sig num pubkey</c> becomes <c>num + (the signature is valid)</c>.</summary>
        private P2mrSpendError CheckSigAdd(List<byte[]> stack)
        {
            if (stack.Count < 3)
                return P2mrSpendError.InvalidStackOperation;
            if (ReadNumber(stack[^2], out var number) is not P2mrSpendError.None and var numberError)
                return numberError;

            var error = CheckSig(stack[^3], stack[^1], out var success);
            if (error != P2mrSpendError.None)
                return error;

            stack.RemoveRange(stack.Count - 3, 3);
            stack.Add(WriteNumber(number + (success ? 1 : 0)));
            return P2mrSpendError.None;
        }

        /// <summary><c>EvalChecksigP2MR</c>.</summary>
        private P2mrSpendError CheckSig(byte[] signature, byte[] publicKey, out bool success)
        {
            success = signature.Length != 0;
            if (success)
            {
                // The sigops per witness size test of BIP 342; an unknown key type counts too.
                _validationWeightLeft -= ValidationWeightPerSigOp;
                if (_validationWeightLeft < 0)
                    return P2mrSpendError.ValidationWeight;
            }

            if (publicKey.Length == 0)
                return P2mrSpendError.EmptyPubKey;

            switch (Classify(publicKey))
            {
                case KeyClass.Known:
                    return success
                               ? _verifier._signer.VerifySignature(_leafVersion, publicKey, signature, _sighash)
                               : P2mrSpendError.None;
                case KeyClass.Malformed:
                    return P2mrSpendError.PubKeySize;
                default:
                    // An unknown public key type: a check with a non-empty signature succeeds.
                    return _standard ? P2mrSpendError.DiscourageUpgradablePubKeyType : P2mrSpendError.None;
            }
        }

        private KeyClass Classify(byte[] publicKey)
        {
            if (_leafVersion == P2mrConstants.LeafVersionEcc)
                return publicKey.Length is P2mrConstants.EccKeyP521Len or P2mrConstants.EccKeyHybridSecp256K1Len
                           ? KeyClass.Known
                           : KeyClass.Unknown;

            var expected = publicKey[0] switch
            {
                P2mrConstants.KeyTypeShrincs => P2mrConstants.PqcKeyShrincsLen,
                P2mrConstants.KeyTypeHybrid => P2mrConstants.PqcKeyHybridLen,
                P2mrConstants.KeyTypeHybridSecp256K1 => P2mrConstants.PqcKeyHybridSecp256K1Len,
                _ => 0
            };
            if (expected == 0)
                return KeyClass.Unknown;

            return publicKey.Length == expected ? KeyClass.Known : KeyClass.Malformed;
        }

        private enum KeyClass
        {
            Known,
            Malformed,
            Unknown
        }
    }
}