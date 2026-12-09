using System.Buffers.Binary;
using System.Diagnostics;
using ChingSerials.Core.Session;

namespace ChingSerials.Core.Modbus;

public sealed partial class ModbusMasterEngine
{
    public Task<ModbusTransactionResult> ReadOnceAsync(
        IPortSession session,
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        int timeoutMs = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (slaveId is 0 or > ModbusRtuCodec.MaxSlaveId)
        {
            return Task.FromResult(RecordResult(Failure(
                ModbusErrorKind.InvalidRequest,
                "Read requests require a unicast slave address (1-247).",
                functionCode,
                slaveId,
                startAddress,
                quantity,
                elapsedMs: 0)));
        }

        if (!ModbusRtuCodec.IsReadFunction(functionCode)
            || !ModbusRtuCodec.IsValidAddressRange(startAddress, quantity, ModbusRtuCodec.MaxQuantityFor(functionCode)))
        {
            return Task.FromResult(RecordResult(Failure(
                ModbusErrorKind.InvalidRequest,
                "Invalid read function code or address/quantity range.",
                functionCode,
                slaveId,
                startAddress,
                quantity,
                elapsedMs: 0)));
        }

        var frame = ModbusRtuCodec.BuildReadRequest(slaveId, functionCode, startAddress, quantity);
        return ExecuteTransactionAsync(session, slaveId, functionCode, startAddress, quantity, singleValue: 0, frame, timeoutMs, ct);
    }

    public Task<ModbusTransactionResult> WriteSingleCoilAsync(
        IPortSession session,
        byte slaveId,
        ushort address,
        bool value,
        int timeoutMs = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (slaveId > ModbusRtuCodec.MaxSlaveId)
        {
            return Task.FromResult(RecordResult(Failure(
                ModbusErrorKind.InvalidRequest,
                "Slave address must be between 0 and 247.",
                ModbusFunctionCode.WriteSingleCoil,
                slaveId,
                address,
                1,
                elapsedMs: 0)));
        }

        var rawVal = value ? (ushort)0xFF00 : (ushort)0x0000;
        var frame = ModbusRtuCodec.BuildWriteSingleCoil(slaveId, address, value);
        return ExecuteTransactionAsync(session, slaveId, ModbusFunctionCode.WriteSingleCoil, address, 1, rawVal, frame, timeoutMs, ct);
    }

    public Task<ModbusTransactionResult> WriteSingleRegisterAsync(
        IPortSession session,
        byte slaveId,
        ushort address,
        ushort value,
        int timeoutMs = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (slaveId > ModbusRtuCodec.MaxSlaveId)
        {
            return Task.FromResult(RecordResult(Failure(
                ModbusErrorKind.InvalidRequest,
                "Slave address must be between 0 and 247.",
                ModbusFunctionCode.WriteSingleRegister,
                slaveId,
                address,
                1,
                elapsedMs: 0)));
        }

        var frame = ModbusRtuCodec.BuildWriteSingleRegister(slaveId, address, value);
        return ExecuteTransactionAsync(session, slaveId, ModbusFunctionCode.WriteSingleRegister, address, 1, value, frame, timeoutMs, ct);
    }

    public Task<ModbusTransactionResult> WriteMultipleCoilsAsync(
        IPortSession session,
        byte slaveId,
        ushort startAddress,
        ReadOnlyMemory<bool> values,
        int timeoutMs = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (slaveId > ModbusRtuCodec.MaxSlaveId
            || !ModbusRtuCodec.IsValidAddressRange(startAddress, values.Length, ModbusRtuCodec.MaxWriteCoils))
        {
            return Task.FromResult(RecordResult(Failure(
                ModbusErrorKind.InvalidRequest,
                "Invalid slave address or coil address/count range.",
                ModbusFunctionCode.WriteMultipleCoils,
                slaveId,
                startAddress,
                (ushort)Math.Min(values.Length, ushort.MaxValue),
                elapsedMs: 0)));
        }

        var frame = ModbusRtuCodec.BuildWriteMultipleCoils(slaveId, startAddress, values.Span);
        return ExecuteTransactionAsync(session, slaveId, ModbusFunctionCode.WriteMultipleCoils, startAddress, (ushort)values.Length, 0, frame, timeoutMs, ct);
    }

    public Task<ModbusTransactionResult> WriteMultipleRegistersAsync(
        IPortSession session,
        byte slaveId,
        ushort startAddress,
        ReadOnlyMemory<ushort> values,
        int timeoutMs = 500,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (slaveId > ModbusRtuCodec.MaxSlaveId
            || !ModbusRtuCodec.IsValidAddressRange(startAddress, values.Length, ModbusRtuCodec.MaxWriteRegisters))
        {
            return Task.FromResult(RecordResult(Failure(
                ModbusErrorKind.InvalidRequest,
                "Invalid slave address or register address/count range.",
                ModbusFunctionCode.WriteMultipleRegisters,
                slaveId,
                startAddress,
                (ushort)Math.Min(values.Length, ushort.MaxValue),
                elapsedMs: 0)));
        }

        var frame = ModbusRtuCodec.BuildWriteMultipleRegisters(slaveId, startAddress, values.Span);
        return ExecuteTransactionAsync(session, slaveId, ModbusFunctionCode.WriteMultipleRegisters, startAddress, (ushort)values.Length, 0, frame, timeoutMs, ct);
    }

    private async Task<ModbusTransactionResult> ExecuteTransactionAsync(
        IPortSession session,
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        ushort singleValue,
        byte[] requestFrame,
        int timeoutMs,
        CancellationToken ct)
    {
        var clampedTimeout = Math.Clamp(timeoutMs, MinTimeoutMs, MaxTimeoutMs);
        var sw = Stopwatch.StartNew();

        if (session.State != SessionState.Connected)
        {
            return RecordResult(Failure(ModbusErrorKind.NotConnected, null, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
        }

        try
        {
            await _txLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return RecordResult(Failure(ModbusErrorKind.Cancelled, null, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
        }

        PendingWaiter? waiter = null;
        using var consumerLease = _decoder.AcquireConsumer();
        try
        {
            if (_disposed || session.State != SessionState.Connected)
            {
                return RecordResult(Failure(ModbusErrorKind.NotConnected, null, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
            }

            SetBusy(true);

            // Flush any stale partial RX bytes buffered from a prior timed-out transaction BEFORE
            // arming _waiter and stamping sentAtUtc: keeps corrupted/truncated fragments visible in
            // the decoder for diagnostics (R4) while guaranteeing they can never match this request.
            _decoder.FlushPending();
            var sentAtUtc = DateTimeOffset.UtcNow;

            // Broadcast writes (Slave ID 0) never expect a slave reply per Modbus RTU specification.
            var expectsReply = slaveId != 0;
            if (expectsReply)
            {
                waiter = new PendingWaiter(slaveId, functionCode, startAddress, quantity, singleValue, sentAtUtc);
                lock (_stateLock)
                {
                    _waiter = waiter;
                }
            }

            try
            {
                await session.SendRawWithResultAsync(requestFrame, FrameOrigin.User, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return RecordResult(Failure(ModbusErrorKind.Cancelled, null, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
            }
            catch (Exception ex)
            {
                return RecordResult(Failure(ModbusErrorKind.TransportError, ex.Message, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
            }

            if (!expectsReply)
            {
                return RecordResult(new ModbusTransactionResult(
                    TransactionId: 0,
                    Succeeded: true,
                    ModbusErrorKind.None,
                    ModbusExceptionCode.None,
                    null,
                    functionCode,
                    slaveId,
                    startAddress,
                    quantity,
                    [],
                    [],
                    ResponseFrame: null,
                    (int)sw.ElapsedMilliseconds));
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(clampedTimeout);

            ModbusDecodedFrame response;
            try
            {
                response = await waiter!.Tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested
                && !ct.IsCancellationRequested
                && !waiter!.Tcs.Task.IsCanceled)
            {
                return RecordResult(Failure(ModbusErrorKind.Timeout, null, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
            }
            catch (OperationCanceledException)
            {
                return RecordResult(Failure(ModbusErrorKind.Cancelled, null, functionCode, slaveId, startAddress, quantity, (int)sw.ElapsedMilliseconds));
            }

            return RecordResult(EvaluateResponse(response, functionCode, slaveId, startAddress, quantity, singleValue, sw));
        }
        finally
        {
            if (waiter is not null)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_waiter, waiter))
                    {
                        _waiter = null;
                    }
                }
            }

            SetBusy(false);
            try
            {
                _txLock.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static ModbusTransactionResult EvaluateResponse(
        ModbusDecodedFrame response,
        ModbusFunctionCode functionCode,
        byte slaveId,
        ushort startAddress,
        ushort quantity,
        ushort singleValue,
        Stopwatch sw)
    {
        var elapsed = (int)sw.ElapsedMilliseconds;
        if (response.Kind == ModbusFrameKind.Exception)
        {
            return new ModbusTransactionResult(
                0, false, ModbusErrorKind.Exception, response.ExceptionCode, null,
                functionCode, slaveId, startAddress, quantity, [], [], response, elapsed);
        }

        if (response.Kind != ModbusFrameKind.Response)
        {
            return new ModbusTransactionResult(
                0, false, ModbusErrorKind.InvalidResponse, ModbusExceptionCode.None, null,
                functionCode, slaveId, startAddress, quantity, [], [], response, elapsed);
        }

        // Reconcile response payload dimensions & echoed fields strictly against the request.
        switch (functionCode)
        {
            case ModbusFunctionCode.ReadHoldingRegisters:
            case ModbusFunctionCode.ReadInputRegisters:
                if (response.Registers.Length != quantity)
                {
                    return new ModbusTransactionResult(
                        0, false, ModbusErrorKind.InvalidResponse, ModbusExceptionCode.None, null,
                        functionCode, slaveId, startAddress, quantity, [], [], response, elapsed,
                        ExpectedCount: quantity, ActualCount: response.Registers.Length);
                }

                break;

            case ModbusFunctionCode.ReadCoils:
            case ModbusFunctionCode.ReadDiscreteInputs:
                var expectedBytes = (quantity + 7) / 8;
                var actualBytes = response.RawBytes.Length >= 3 ? response.RawBytes[2] : 0;
                if (actualBytes != expectedBytes || response.Coils.Length < quantity)
                {
                    return new ModbusTransactionResult(
                        0, false, ModbusErrorKind.InvalidResponse, ModbusExceptionCode.None, null,
                        functionCode, slaveId, startAddress, quantity, [], [], response, elapsed,
                        ExpectedCount: expectedBytes, ActualCount: actualBytes);
                }

                break;

            case ModbusFunctionCode.WriteSingleCoil:
            case ModbusFunctionCode.WriteSingleRegister:
                if (response.StartAddress != startAddress
                    || response.RawBytes.Length < 6
                    || BinaryPrimitives.ReadUInt16BigEndian(response.RawBytes.AsSpan(4, 2)) != singleValue)
                {
                    return new ModbusTransactionResult(
                        0, false, ModbusErrorKind.InvalidResponse, ModbusExceptionCode.None, null,
                        functionCode, slaveId, startAddress, quantity, [], [], response, elapsed);
                }

                break;

            case ModbusFunctionCode.WriteMultipleCoils:
            case ModbusFunctionCode.WriteMultipleRegisters:
                if (response.StartAddress != startAddress || response.Quantity != quantity)
                {
                    return new ModbusTransactionResult(
                        0, false, ModbusErrorKind.InvalidResponse, ModbusExceptionCode.None, null,
                        functionCode, slaveId, startAddress, quantity, [], [], response, elapsed,
                        ExpectedCount: quantity, ActualCount: response.Quantity ?? 0);
                }

                break;
        }

        var coils = response.Coils.Length > quantity && ModbusRtuCodec.IsCoilFunction(functionCode)
            ? response.Coils[..quantity]
            : response.Coils;

        return new ModbusTransactionResult(
            TransactionId: 0,
            Succeeded: true,
            ModbusErrorKind.None,
            ModbusExceptionCode.None,
            null,
            functionCode,
            slaveId,
            startAddress,
            quantity,
            response.Registers,
            coils,
            response,
            elapsed);
    }

    private void OnDecoderFrameDecoded(object? sender, ModbusDecodedFrame decoded)
    {
        PendingWaiter? waiter = null;
        if (decoded.Direction == FrameDirection.Rx)
        {
            lock (_stateLock)
            {
                if (_waiter is { } current && MatchesWaiter(current, decoded))
                {
                    waiter = current;
                    _waiter = null;
                }
            }
        }

        waiter?.Tcs.TrySetResult(decoded);
        FrameDecoded?.Invoke(this, decoded);
    }

    private static bool MatchesWaiter(PendingWaiter waiter, ModbusDecodedFrame decoded)
    {
        if (decoded.Direction != FrameDirection.Rx
            || decoded.SlaveId != waiter.SlaveId
            || decoded.Timestamp < waiter.SentAtUtc)
        {
            return false;
        }

        var expectedFc = (byte)waiter.FunctionCode;

        // Only match CRC-valid Exception or Response frames; corrupted/noise frames should let the
        // waiter receive a valid reply or honestly time out rather than misreporting a CRC error.
        if (decoded.Kind == ModbusFrameKind.Exception)
        {
            return decoded.FunctionCodeRaw == (byte)(expectedFc | 0x80);
        }

        if (decoded.Kind != ModbusFrameKind.Response || decoded.FunctionCodeRaw != expectedFc)
        {
            return false;
        }

        return waiter.FunctionCode switch
        {
            ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteSingleRegister =>
                decoded.StartAddress == waiter.StartAddress
                && decoded.RawBytes.Length >= 6
                && BinaryPrimitives.ReadUInt16BigEndian(decoded.RawBytes.AsSpan(4, 2)) == waiter.SingleValue,
            ModbusFunctionCode.WriteMultipleCoils or ModbusFunctionCode.WriteMultipleRegisters =>
                decoded.StartAddress == waiter.StartAddress,
            _ => true,
        };
    }

    private void SetBusy(bool isBusy)
    {
        lock (_stateLock)
        {
            if (_status.IsBusy == isBusy)
            {
                return;
            }

            _status = _status with { IsBusy = isBusy };
        }

        RaiseStatusChanged();
    }

    private ModbusTransactionResult RecordResult(ModbusTransactionResult result)
    {
        var stamped = result with { TransactionId = Interlocked.Increment(ref _nextTransactionId) };
        lock (_stateLock)
        {
            _status = _status with
            {
                SuccessCount = stamped.Succeeded ? _status.SuccessCount + 1 : _status.SuccessCount,
                ErrorCount = stamped.Succeeded || stamped.ErrorKind == ModbusErrorKind.Cancelled ? _status.ErrorCount : _status.ErrorCount + 1,
                LastResult = stamped,
            };
        }

        RaiseStatusChanged();
        return stamped;
    }

    private static ModbusTransactionResult Failure(
        ModbusErrorKind kind,
        string? detail,
        ModbusFunctionCode fc,
        byte slaveId,
        ushort startAddress,
        ushort quantity,
        int elapsedMs) =>
        new(0, false, kind, ModbusExceptionCode.None, detail, fc, slaveId, startAddress, quantity, [], [], null, elapsedMs);

    private sealed class PendingWaiter(
        byte slaveId,
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        ushort singleValue,
        DateTimeOffset sentAtUtc)
    {
        public byte SlaveId { get; } = slaveId;

        public ModbusFunctionCode FunctionCode { get; } = functionCode;

        public ushort StartAddress { get; } = startAddress;

        public ushort Quantity { get; } = quantity;

        public ushort SingleValue { get; } = singleValue;

        public DateTimeOffset SentAtUtc { get; } = sentAtUtc;

        public TaskCompletionSource<ModbusDecodedFrame> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
