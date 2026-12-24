using System.Reflection;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// One of two people saving the same thing. The test's service stand-in reports the read through
/// <see cref="Read"/> and sends the write through <see cref="HeldAsync"/>, which waits until the test
/// opens <see cref="MayWrite"/>.
/// </summary>
internal abstract class Editor
{
    public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource AtWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource MayWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Runs both saves with each held at its write, and returns the answers in the order the writes ran.
    /// </summary>
    public static async Task<(TEditor Editor, IActionResult Answer)[]> SaveBothAsync<TEditor>(
        TEditor starting,
        TEditor other,
        bool starterWritesFirst,
        Func<TEditor, Task<IActionResult>> save)
        where TEditor : Editor
    {
        // The first editor reads and stops at its write.
        Task<IActionResult> startingSave = save(starting);
        await Task.WhenAny(starting.AtWrite.Task, startingSave);

        // The other editor starts while the first is held. Its read runs at once only when nothing
        // keeps it out while the first editor is between its read and its write.
        Task<IActionResult> otherSave = save(other);
        bool bothRead = other.Read.Task.IsCompleted;
        if (bothRead)
        {
            await Task.WhenAny(other.AtWrite.Task, otherSave);
        }

        if (starterWritesFirst || !bothRead)
        {
            starting.MayWrite.TrySetResult();
            IActionResult startingAnswer = await startingSave;
            other.MayWrite.TrySetResult();
            return [(starting, startingAnswer), (other, await otherSave)];
        }

        other.MayWrite.TrySetResult();
        IActionResult otherAnswer = await otherSave;
        starting.MayWrite.TrySetResult();
        return [(other, otherAnswer), (starting, await startingSave)];
    }

    public static string Describe(IActionResult answer)
        => answer is ObjectResult { StatusCode: { } status } ? status.ToString() : answer.GetType().Name;

    /// <summary>The stored version a refused save answers with.</summary>
    public static T CurrentOf<T>(IActionResult? refused)
    {
        ChangedElsewhereResponse<T> body = Assert.IsType<ChangedElsewhereResponse<T>>(
            Assert.IsType<ConflictObjectResult>(refused).Value);
        Assert.Equal("changed-elsewhere", body.Error);
        return body.Current;
    }

    protected object? Reading(MethodInfo method, object service, object?[]? args)
    {
        Read.TrySetResult();
        return method.Invoke(service, args);
    }

    protected async Task<T> HeldAsync<T>(Func<Task<T>> write)
    {
        AtWrite.TrySetResult();
        await MayWrite.Task;
        return await write();
    }
}
