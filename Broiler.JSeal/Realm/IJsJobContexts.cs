namespace Broiler.JSeal;

/// <summary>
/// A host's say over the context a guest's jobs run in: asked when script registers a callback, and again
/// when the job that calls it is due.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is for a host whose realm speaks for more than one party</b>, a page and the frames in it for
/// instance. Which of them is speaking is the host's own state, switched before a frame's script runs and
/// switched back after it. A promise reaction runs later than that. Where nobody asks, it runs as whoever is
/// speaking when the queue is drained, which is the page: with its cookies, its address and its rights.
/// ECMAScript leaves this to the host (<c>HostMakeJobCallback</c>, <c>HostCallJobCallback</c>), and a browser
/// answers with the incumbent settings object.
/// </para>
/// <para>
/// <b>What is asked about.</b> A promise reaction and an <c>await</c> run in the context their <c>then</c> or
/// <c>await</c> ran in, whoever settles the promise; the call of a thenable's <c>then</c> in the one the
/// promise was resolved in; and what an <c>import()</c> leads to in the one the <c>import()</c> ran in, however
/// late the module map completes it. A <c>FinalizationRegistry</c>'s cleanup would run in the one its registry
/// was made in; the language leaves it to an engine whether it ever does, and Broiler.VM never does here. A job
/// the host queued itself, with <see cref="IJsJobs.EnqueueJob"/>, is the host's own and is not asked about, and
/// neither is what a provider does for itself.
/// </para>
/// <para>
/// <b>Modules.</b> A module is one for the whole realm and its body runs once, in the context of the evaluation
/// that reached it first. What a graph needs is asked of the <see cref="IJsModuleHost"/> as it is found, from
/// the host's own tasks, and so in no party's context. In HTML every document has modules of its own. A host
/// with several documents in one realm therefore puts the document into its module keys and script labels, and
/// reads there whose request it is answering.
/// </para>
/// <para>
/// A host sets it on <see cref="JsRealmOptions.JobContexts"/> after checking
/// <see cref="JsCapabilities.JobContexts"/>. A provider that cannot ask refuses to build the realm, rather than
/// let a frame's jobs run as the page.
/// </para>
/// </remarks>
public interface IJsJobContexts
{
    /// <summary>
    /// Answers the context the running code speaks for, as it registers a callback a later job will call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The realm keeps the answer for as long as the callback may still be called, and hands it back to
    /// <see cref="Run"/>; it means nothing to the realm, and <see langword="null"/> is an answer like any other.
    /// </para>
    /// <para>
    /// It is asked in the middle of the engine's work, on the thread guest code runs on, so it answers from the
    /// host's own state and does not call the realm. <b>An exception from it ends the entry into the realm that
    /// asked</b>, since without an answer the callback would run as the wrong party: the callback is never
    /// registered, the script does not go on and cannot catch anything, and the host that made the entry gets a
    /// <see cref="JsEngineException"/> with the host's own exception inside. The realm lives on.
    /// </para>
    /// </remarks>
    object? Capture();

    /// <summary>
    /// Runs one due job in the context it was registered in, by calling <paramref name="job"/> once; or leaves
    /// it out, by not calling it.
    /// </summary>
    /// <param name="context">What <see cref="Capture"/> answered when the callback was registered.</param>
    /// <param name="job">The job. It can be called once, inside this call and on its thread.</param>
    /// <remarks>
    /// <para>
    /// <b>Leaving a job out</b> is what a document gets that has been navigated away from: its script runs no
    /// more. The promise the job would have settled stays pending, and the queue goes on with the next one.
    /// </para>
    /// <para>
    /// What the job throws does not pass through here. <see cref="IJsJobs.DrainJobs"/> reports it once this has
    /// returned, with the text the value read as where it was thrown. A host that then looks into
    /// <see cref="JsEngineException.Thrown"/> may run the guest's code by it, as whoever is speaking by then. An
    /// exception of the host's own stops the drain, as a throwing job does, and leaves it as it was thrown.
    /// </para>
    /// </remarks>
    void Run(object? context, Action job);
}
