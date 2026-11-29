using Anthropic.Models.Messages;
using System;
using System.Collections.Generic;
using System.Text;

namespace ClaudeHarness;

public class UsageTracker
{ // $ per million tokens. Fill these in from the Azure pricing page for YOUR deployment.
    public decimal InputPricePerM = 1.00m;
    public decimal OutputPricePerM = 5.00m;
    // Cache multipliers on the input price (see 7b)
    const decimal CacheWriteMult = 1.25m;
    const decimal CacheReadMult = 0.10m;

    public long TotalInput, TotalCacheWrite, TotalCacheRead, TotalOutput;
    public int Calls;
    public long LastContextSize;   // total input tokens of the most recent call

    public void Record(Usage u)
    {
        long input = u.InputTokens;
        long write = u.CacheCreationInputTokens ?? 0;
        long read = u.CacheReadInputTokens ?? 0;
        long output = u.OutputTokens;

        TotalInput += input;
        TotalCacheWrite += write;
        TotalCacheRead += read;
        TotalOutput += output;
        Calls++;
        LastContextSize = input + write + read + output;

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"   [context: {LastContextSize:N0} tok | in {input:N0}, cache-write {write:N0}, cache-read {read:N0}, out {output:N0} | ${Cost(input, write, read, output):F4}]");
        Console.ResetColor();
    }

    decimal Cost(long input, long write, long read, long output) =>
        (input + write * CacheWriteMult + read * CacheReadMult) * InputPricePerM / 1_000_000m
        + output * OutputPricePerM / 1_000_000m;

    public void PrintStats() => Console.WriteLine(
        $"Calls: {Calls} | input {TotalInput:N0}, cache-write {TotalCacheWrite:N0}, cache-read {TotalCacheRead:N0}, output {TotalOutput:N0}\n" +
        $"Estimated session cost: ${Cost(TotalInput, TotalCacheWrite, TotalCacheRead, TotalOutput):F4}\n");
}
