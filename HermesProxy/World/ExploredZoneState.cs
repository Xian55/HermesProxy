using System;
using System.Collections;
using System.Collections.Generic;

using HermesProxy.World.Client;

namespace HermesProxy.World;

/// <summary>
/// Per-session legacy and modern explored-zone shadows for the current player.
/// </summary>
/// <remarks>
/// Keeping both bitmasks lets the proxy remap only the fields the legacy packet carries, rebuild
/// the mapped modern words, and send only the words that actually changed. That preserves explored
/// zones on a Values delta with no cached legacy create and avoids emitting the entire 32/64/192
/// word array on every discovery.
/// </remarks>
internal sealed class ExploredZoneState
{
    private readonly ExploredZoneMapping _mapping;
    private readonly uint[] _legacyWords;
    private readonly ulong[] _modernWords;
    private readonly ulong[] _scratchModernWords;
    private readonly int[] _changedWords;

    public ExploredZoneState(ExploredZoneMapping mapping)
    {
        _mapping = mapping;
        _legacyWords = new uint[mapping.LegacyFieldCount];
        _modernWords = new ulong[mapping.ModernWordCount];
        _scratchModernWords = new ulong[mapping.ModernWordCount];
        _changedWords = new int[mapping.ModernWordCount];
    }

    public int ChangedWordCount { get; private set; }

    public ReadOnlySpan<int> ChangedWords => _changedWords.AsSpan(0, ChangedWordCount);

    public ReadOnlySpan<ulong> ModernWords => _modernWords;

    public ulong GetModernWord(int wordIndex) => _modernWords[wordIndex];

    public void Reset()
    {
        Array.Clear(_legacyWords);
        Array.Clear(_modernWords);
        ChangedWordCount = 0;
    }

    /// <summary>
    /// Merges the explored-zone fields carried by this update into the legacy shadow, maps the
    /// full shadow into modern words, and records only the modern words whose value changed.
    /// </summary>
    public void Apply(
        BitArray updateMaskArray,
        int exploredZonesField,
        IReadOnlyDictionary<int, UpdateField> updates)
    {
        ChangedWordCount = 0;

        for (int field = 0; field < _legacyWords.Length; field++)
        {
            int index = exploredZonesField + field;
            if (index < updateMaskArray.Length &&
                updateMaskArray[index] &&
                updates.TryGetValue(index, out UpdateField value))
            {
                _legacyWords[field] = value.UInt32Value;
            }
        }

        Array.Clear(_scratchModernWords);
        for (int field = 0; field < _legacyWords.Length; field++)
        {
            uint word = _legacyWords[field];
            while (word != 0)
            {
                int bitInWord = BitOperations.TrailingZeroCount(word);
                int legacyBit = field * 32 + bitInWord;
                if (_mapping.RemappedBits.TryGetValue(legacyBit, out int[]? modernBits))
                {
                    foreach (int modernBit in modernBits)
                        _scratchModernWords[modernBit >> 6] |= 1UL << (modernBit & 63);
                }
                else
                {
                    _scratchModernWords[legacyBit >> 6] |= 1UL << (legacyBit & 63);
                }
                word &= word - 1;
            }
        }

        for (int word = 0; word < _modernWords.Length; word++)
        {
            if (_modernWords[word] == _scratchModernWords[word])
                continue;
            _modernWords[word] = _scratchModernWords[word];
            _changedWords[ChangedWordCount++] = word;
        }
    }
}
