using Aiursoft.Canon.TaskQueue;

namespace Aiursoft.HowToCookViewer.Services.Agents;

/// <summary>Application adapter for the existing fixed-lane task queue.</summary>
public interface IRecipeConversationQueue
{
    void Enqueue(int lane, string name, Func<Task> work);
}

public sealed class RecipeConversationQueue(ServiceTaskQueue queue) : IRecipeConversationQueue
{
    public void Enqueue(int lane, string name, Func<Task> work) =>
        queue.QueueWithDependency<IServiceProvider>($"HowToCookAgent-{lane}", name, _ => work());
}
