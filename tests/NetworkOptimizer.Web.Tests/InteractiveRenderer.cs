using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// Renders one component, raises events on its elements, and reads the HTML after each. A small stand-in for bunit,
/// which this project does not use. OnAfterRender does not run.
/// </summary>
public sealed class InteractiveRenderer : StaticHtmlRenderer
{
    private HtmlRootComponent _root;
    private int _rootId;

    public InteractiveRenderer(IServiceProvider services) : base(services, NullLoggerFactory.Instance) =>
        typeof(StaticHtmlRenderer).GetProperty("ElementReferenceContext", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(this, new WebElementReferenceContext(services.GetRequiredService<IJSRuntime>()));

    public async Task RenderAsync<T>(Dictionary<string, object?> parameters) where T : IComponent => await Dispatcher.InvokeAsync(async () =>
    {
        _rootId = Begin(typeof(T), parameters);
        await _root.QuiescenceTask;
    });

    public Task<string> HtmlAsync() => Dispatcher.InvokeAsync(() => _root.ToHtmlString());

    /// <summary>Raises an event on the first element with that handler and, when given, that attribute value.</summary>
    public Task RaiseAsync(string handler, EventArgs args, string? attribute = null, string? value = null) =>
        Dispatcher.InvokeAsync(() =>
        {
            var id = Find(_rootId, handler, attribute, value)
                ?? throw new InvalidOperationException($"No element has {handler} with {attribute}={value}");
            return (Task)((dynamic)this).DispatchEventAsync(id, null, args);
        });

    private int Begin(Type type, Dictionary<string, object?> parameters)
    {
        _root = BeginRenderingComponent(type, ParameterView.FromDictionary(parameters));
        // The struct keeps its component id to itself; the first component a renderer gets is 0.
        return 0;
    }

    // Read dynamically: the frame types are Blazor's own and can change, so nothing here compiles against them.
    private static readonly MethodInfo Frames = typeof(Microsoft.AspNetCore.Components.RenderTree.Renderer).GetMethod("GetCurrentRenderTreeFrames", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private ulong? Find(int componentId, string handler, string? attribute, string? value)
    {
        dynamic range = Frames.Invoke(this, [componentId])!;
        int count = range.Count;
        var frames = ((Array)range.Array).Cast<object>().Take(count).ToArray();
        string Kind(int i) => ((dynamic)frames[i]).FrameType.ToString();
        for (var i = 0; i < count; i++)
        {
            if (Kind(i) == "Component" && Find((int)((dynamic)frames[i]).ComponentId, handler, attribute, value) is { } nested)
                return nested;
            if (Kind(i) != "Element") continue;
            ulong id = 0;
            var matches = attribute == null;
            for (var j = i + 1; j < count && Kind(j) == "Attribute"; j++)
            {
                dynamic a = frames[j];
                string name = a.AttributeName;
                object? held = a.AttributeValue;
                if (name == handler) id = a.AttributeEventHandlerId;
                if (name == attribute && held?.ToString() == value) matches = true;
            }
            if (id != 0 && matches) return id;
        }
        return null;
    }
}
/// <summary>Accepts every call and returns the default.</summary>
public sealed class NullJsRuntime : IJSRuntime
{
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
}