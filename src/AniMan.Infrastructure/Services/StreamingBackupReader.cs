using System.Text;
using System.Text.Json;
using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;

namespace AniMan.Infrastructure.Services;

/// <summary>
/// Streams a backup JSON file with a fixed-size chunk buffer and <see cref="Utf8JsonReader"/>,
/// validating one item at a time so large files never materialize a full-file JSON DOM.
/// </summary>
internal static class StreamingBackupReader
{
    internal const int DefaultBufferSize = 64 * 1024; // 64 KB
    internal const int DefaultInMemoryItemLimit = 256;
    internal const long DefaultInMemoryByteLimit = 1024 * 1024; // 1 MB
    private const int MaxSingleElementBytes = 32 * 1024 * 1024; // 32 MB safety cap per item

    private static readonly JsonSerializerOptions CompactStageOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new UtcDateTimeConverter() }
    };

    public static async Task<Result<BackupValidation>> ReadAsync(
        string filePath,
        JsonSerializerOptions options,
        long maxBackupSizeBytes,
        bool verifyOnly = false,
        Action<double>? reportProgress = null,
        int initialBufferSize = DefaultBufferSize,
        int inMemoryItemLimit = DefaultInMemoryItemLimit,
        long inMemoryByteLimit = DefaultInMemoryByteLimit,
        string? stagingDirectory = null,
        CancellationToken ct = default)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            return Result<BackupValidation>.Failure($"Backup file not found: {filePath}", ErrorKind.BackupInvalid);

        if (fileInfo.Length > maxBackupSizeBytes)
        {
            var limitMb = Math.Max(1, maxBackupSizeBytes / (1024 * 1024));
            return Result<BackupValidation>.Failure(
                $"Backup file is too large (maximum {limitMb} MB).", ErrorKind.BackupTooLarge);
        }

        string? stagedPath = null;
        StreamWriter? stageWriter = null;
        var transferredOwnership = false;

        try
        {
            await using var stream = new FileStream(
                filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

            var reader = new ChunkedJsonReader(stream, fileInfo.Length, initialBufferSize);
            await reader.InitializeAsync(ct).ConfigureAwait(false);

            var (rootToken, _) = await reader.ReadNextTokenAsync(ct).ConfigureAwait(false);
            if (rootToken != JsonTokenType.StartObject)
                return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);

            var hasSchemaVersion = false;
            var schemaVersion = 0;
            var hasExportedAt = false;
            var exportedAt = default(DateTime);
            var statuses = new List<StatusDto>();
            var inMemoryItems = verifyOnly ? null : new List<(LibraryItemDto Item, MediaType Type)>();
            long inMemoryBytes = 0;
            var validCount = 0;
            var errors = new List<(int Row, string Field)>();
            var duplicates = new List<int>();
            var missingMetadata = new List<int>();
            var dateWarnings = new List<int>();
            var seen = new HashSet<(int, MediaType)>();
            var lastReportedFraction = -1.0;

            void ReportFraction(double fraction)
            {
                if (reportProgress is null) return;
                var clamped = Math.Clamp(fraction, 0, 1);
                if (clamped - lastReportedFraction >= 0.01 || clamped >= 1.0)
                {
                    lastReportedFraction = clamped;
                    reportProgress(clamped);
                }
            }

            ReportFraction(0);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var (token, propName) = await reader.ReadNextTokenAsync(ct).ConfigureAwait(false);
                if (token == JsonTokenType.EndObject)
                    break;
                if (token != JsonTokenType.PropertyName)
                    return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);

                switch (propName)
                {
                    case "schemaVersion":
                    {
                        var (valToken, start, len) = await reader.ReadNextValueAsync(allowEndArray: false, ct).ConfigureAwait(false);
                        if (valToken != JsonTokenType.Number)
                            return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);
                        schemaVersion = JsonSerializer.Deserialize<int>(reader.GetSlice(start, len), options);
                        reader.ReleaseSlice();
                        hasSchemaVersion = true;
                        if (schemaVersion > ExportService.CurrentSchemaVersion)
                        {
                            return Result<BackupValidation>.Failure(
                                $"Backup schema version {schemaVersion} is newer than supported ({ExportService.CurrentSchemaVersion}).",
                                ErrorKind.BackupTooNew);
                        }
                        if (schemaVersion < 1)
                            return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);
                        break;
                    }

                    case "exportedAt":
                    {
                        var (valToken, start, len) = await reader.ReadNextValueAsync(allowEndArray: false, ct).ConfigureAwait(false);
                        if (valToken != JsonTokenType.String)
                            return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);
                        exportedAt = JsonSerializer.Deserialize<DateTime>(reader.GetSlice(start, len), options);
                        reader.ReleaseSlice();
                        hasExportedAt = true;
                        break;
                    }

                    case "statuses":
                    {
                        var (arrToken, _) = await reader.ReadNextTokenAsync(ct).ConfigureAwait(false);
                        if (arrToken == JsonTokenType.Null)
                            break;
                        if (arrToken != JsonTokenType.StartArray)
                            return Result<BackupValidation>.Failure("Invalid backup status.", ErrorKind.BackupInvalid);

                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            var (elToken, start, len) = await reader.ReadNextValueAsync(allowEndArray: true, ct).ConfigureAwait(false);
                            if (elToken == JsonTokenType.EndArray)
                                break;
                            if (elToken == JsonTokenType.Null)
                                return Result<BackupValidation>.Failure("Invalid backup status.", ErrorKind.BackupInvalid);

                            var status = JsonSerializer.Deserialize<StatusDto>(reader.GetSlice(start, len), options);
                            reader.ReleaseSlice();
                            if (status is null)
                                return Result<BackupValidation>.Failure("Invalid backup status.", ErrorKind.BackupInvalid);
                            statuses.Add(status);
                        }
                        break;
                    }

                    case "items":
                    {
                        var (arrToken, _) = await reader.ReadNextTokenAsync(ct).ConfigureAwait(false);
                        if (arrToken == JsonTokenType.Null)
                            break;
                        if (arrToken != JsonTokenType.StartArray)
                            return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);

                        var row = 0;
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            var (elToken, start, len) = await reader.ReadNextValueAsync(allowEndArray: true, ct).ConfigureAwait(false);
                            if (elToken == JsonTokenType.EndArray)
                                break;

                            row++;
                            LibraryItemDto? item;
                            try
                            {
                                // A bad date or field type must not hide other recoverable rows.
                                item = JsonSerializer.Deserialize<LibraryItemDto>(reader.GetSlice(start, len), options);
                            }
                            catch (JsonException ex)
                            {
                                errors.Add((row, ex.Path ?? "$"));
                                reader.ReleaseSlice();
                                ReportFraction(reader.FractionConsumed);
                                continue;
                            }

                            reader.ReleaseSlice();

                            if (item is null || item.MalId <= 0)
                                errors.Add((row, "$.malId"));
                            else if (!ExportService.TryParseMediaType(item.MediaType, out var type))
                                errors.Add((row, "$.mediaType"));
                            else if (BackupValidation.InvalidField(item) is { } field)
                                errors.Add((row, field));
                            else if (!seen.Add((item.MalId, type)))
                                duplicates.Add(row);
                            else
                            {
                                validCount++;
                                if (string.IsNullOrWhiteSpace(item.Snapshot?.Title))
                                    missingMetadata.Add(row);
                                // A completed title can be started again later. Preserve both dates.
                                if (item.CompletedAt < item.StartedAt)
                                    dateWarnings.Add(row);

                                if (!verifyOnly)
                                {
                                    if (stageWriter is null)
                                    {
                                        inMemoryItems!.Add((item, type));
                                        inMemoryBytes += len;
                                        if (inMemoryItems.Count > inMemoryItemLimit || inMemoryBytes > inMemoryByteLimit)
                                        {
                                            var dir = stagingDirectory ?? Path.Combine(Path.GetTempPath(), "AniMan-import");
                                            Directory.CreateDirectory(dir);
                                            stagedPath = Path.Combine(dir, $"staged-{Guid.NewGuid():N}.tmp");
                                            stageWriter = new StreamWriter(
                                                new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024),
                                                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                                            foreach (var buffered in inMemoryItems)
                                                await WriteStagedLineAsync(stageWriter, buffered.Item, buffered.Type, ct).ConfigureAwait(false);
                                            inMemoryItems = null;
                                        }
                                    }
                                    else
                                    {
                                        await WriteStagedLineAsync(stageWriter, item, type, ct).ConfigureAwait(false);
                                    }
                                }
                            }

                            ReportFraction(reader.FractionConsumed);
                        }
                        break;
                    }

                    default:
                        await reader.SkipCurrentValueAsync(ct).ConfigureAwait(false);
                        break;
                }

                ReportFraction(reader.FractionConsumed);
            }

            await reader.EnsureEndOfFileAsync(ct).ConfigureAwait(false);

            if (!hasSchemaVersion || schemaVersion < 1 || !hasExportedAt || exportedAt == default)
                return Result<BackupValidation>.Failure("Backup file is empty or invalid.", ErrorKind.BackupInvalid);
            if (schemaVersion > ExportService.CurrentSchemaVersion)
            {
                return Result<BackupValidation>.Failure(
                    $"Backup schema version {schemaVersion} is newer than supported ({ExportService.CurrentSchemaVersion}).",
                    ErrorKind.BackupTooNew);
            }

            if (stageWriter is not null)
            {
                await stageWriter.FlushAsync(ct).ConfigureAwait(false);
                await stageWriter.DisposeAsync().ConfigureAwait(false);
                stageWriter = null;
            }

            ReportFraction(1.0);

            var validation = new BackupValidation(
                statuses, validCount, errors, duplicates, missingMetadata, dateWarnings,
                inMemoryItems, stagedPath, CompactStageOptions);
            transferredOwnership = true;
            return Result<BackupValidation>.Success(validation);
        }
        finally
        {
            if (stageWriter is not null)
            {
                try { await stageWriter.DisposeAsync().ConfigureAwait(false); }
                catch { /* best effort before deleting temp file */ }
            }
            if (!transferredOwnership)
                BackupValidation.TryDeleteFile(stagedPath);
        }
    }

    private static async Task WriteStagedLineAsync(
        StreamWriter writer, LibraryItemDto item, MediaType type, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(new BackupValidation.StagedItem(item, type), CompactStageOptions);
        await writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
    }

    private sealed class ChunkedJsonReader
    {
        private readonly Stream _stream;
        private readonly long _fileLength;
        private readonly int _baseBufferSize;
        private byte[] _buffer;
        private int _offset;
        private int _buffered;
        private long _totalConsumed;
        private bool _isFinalBlock;
        private JsonReaderState _state;

        public ChunkedJsonReader(Stream stream, long fileLength, int initialBufferSize)
        {
            _stream = stream;
            _fileLength = fileLength;
            _baseBufferSize = Math.Max(64, initialBufferSize);
            _buffer = new byte[_baseBufferSize];
            _state = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
        }

        public double FractionConsumed =>
            _fileLength > 0 ? Math.Clamp((double)_totalConsumed / _fileLength, 0, 1) : 1.0;

        public ReadOnlySpan<byte> GetSlice(int start, int length) => _buffer.AsSpan(start, length);

        public void ReleaseSlice()
        {
            var unread = _buffered - _offset;
            if (_buffer.Length > _baseBufferSize && unread <= _baseBufferSize / 2)
            {
                var shrunk = new byte[_baseBufferSize];
                if (unread > 0)
                    Buffer.BlockCopy(_buffer, _offset, shrunk, 0, unread);
                _buffer = shrunk;
                _offset = 0;
                _buffered = unread;
            }
        }

        public async Task InitializeAsync(CancellationToken ct)
        {
            // Read enough bytes to strip an optional UTF-8 BOM before the first Utf8JsonReader call.
            while (_buffered < 3 && !_isFinalBlock)
                await ReadMoreAsync(ct).ConfigureAwait(false);

            if (_buffered >= 3 && _buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
            {
                _offset = 3;
                _totalConsumed = 3;
            }
        }

        public async Task<(JsonTokenType Token, string? PropertyName)> ReadNextTokenAsync(CancellationToken ct)
        {
            while (true)
            {
                if (TryReadNextToken(out var token, out var propName))
                    return (token, propName);

                if (_isFinalBlock)
                    return (JsonTokenType.None, null);

                await FillMoreAsync(ct).ConfigureAwait(false);
            }
        }

        public async Task<(JsonTokenType FirstToken, int Start, int Length)> ReadNextValueAsync(
            bool allowEndArray, CancellationToken ct)
        {
            while (true)
            {
                if (TryReadNextValue(allowEndArray, out var firstToken, out var start, out var length))
                    return (firstToken, start, length);

                if (_isFinalBlock)
                    throw new JsonException("Unexpected end of JSON input.");

                await FillMoreAsync(ct).ConfigureAwait(false);
            }
        }

        public async Task SkipCurrentValueAsync(CancellationToken ct)
        {
            var (first, _) = await ReadNextTokenAsync(ct).ConfigureAwait(false);
            if (first == JsonTokenType.None)
                throw new JsonException("Unexpected end of JSON input.");

            if (first is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
                return;

            var depth = 1;
            while (depth > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (next, _) = await ReadNextTokenAsync(ct).ConfigureAwait(false);
                if (next == JsonTokenType.None)
                    throw new JsonException("Unexpected end of JSON input.");
                if (next is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    depth++;
                else if (next is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    depth--;
            }
        }

        public async Task EnsureEndOfFileAsync(CancellationToken ct)
        {
            while (true)
            {
                if (TryReadNextToken(out var token, out _))
                    throw new JsonException($"Unexpected trailing JSON token: {token}.");

                if (_isFinalBlock)
                    return;

                await FillMoreAsync(ct).ConfigureAwait(false);
            }
        }

        private bool TryReadNextToken(out JsonTokenType token, out string? propName)
        {
            var reader = new Utf8JsonReader(_buffer.AsSpan(_offset, _buffered - _offset), _isFinalBlock, _state);
            if (!reader.Read())
            {
                token = JsonTokenType.None;
                propName = null;
                return false;
            }

            token = reader.TokenType;
            propName = token == JsonTokenType.PropertyName ? reader.GetString() : null;
            Advance(ref reader);
            ReleaseSlice();
            return true;
        }

        private bool TryReadNextValue(bool allowEndArray, out JsonTokenType firstToken, out int start, out int length)
        {
            var reader = new Utf8JsonReader(_buffer.AsSpan(_offset, _buffered - _offset), _isFinalBlock, _state);
            if (!reader.Read())
            {
                firstToken = JsonTokenType.None;
                start = 0;
                length = 0;
                return false;
            }

            firstToken = reader.TokenType;
            if (allowEndArray && firstToken == JsonTokenType.EndArray)
            {
                Advance(ref reader);
                ReleaseSlice();
                start = 0;
                length = 0;
                return true;
            }

            var startRel = (int)reader.TokenStartIndex;
            if (firstToken is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
            {
                start = 0;
                length = 0;
                return false;
            }

            var endRel = (int)reader.BytesConsumed;
            start = _offset + startRel;
            length = endRel - startRel;
            Advance(ref reader);
            return true;
        }

        private void Advance(ref Utf8JsonReader reader)
        {
            var consumed = (int)reader.BytesConsumed;
            _offset += consumed;
            _totalConsumed += consumed;
            _state = reader.CurrentState;
        }

        private async Task FillMoreAsync(CancellationToken ct)
        {
            var unread = _buffered - _offset;
            if (_offset > 0)
            {
                if (unread > 0)
                    Buffer.BlockCopy(_buffer, _offset, _buffer, 0, unread);
                _offset = 0;
                _buffered = unread;
            }

            if (_buffered == _buffer.Length)
            {
                if (_buffer.Length >= MaxSingleElementBytes)
                    throw new InvalidDataException("A single JSON entry exceeds the maximum supported size.");
                Array.Resize(ref _buffer, Math.Min(MaxSingleElementBytes, _buffer.Length * 2));
            }

            await ReadMoreAsync(ct).ConfigureAwait(false);
        }

        private async Task ReadMoreAsync(CancellationToken ct)
        {
            var read = await _stream.ReadAsync(_buffer.AsMemory(_buffered, _buffer.Length - _buffered), ct)
                .ConfigureAwait(false);
            if (read == 0)
                _isFinalBlock = true;
            else
                _buffered += read;
        }
    }
}
