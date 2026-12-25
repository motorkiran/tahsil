using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;

namespace Tahsil.Server.Tests.Admin;

/// <summary>
/// What an administrator does on a rendered page. The element is found and used in one go on the renderer's own
/// dispatcher: the pages load in the background, and a render between the two would leave the event on a stale element.
/// </summary>
internal static class PageActions
{
    /// <summary>Waits for the element that <paramref name="selector"/> finds and clicks it.</summary>
    public static void Press<TComponent>(this IRenderedComponent<TComponent> page, string selector)
        where TComponent : IComponent
    {
        page.WaitForElement(selector);
        page.Press(() => page.Find(selector));
    }

    /// <summary>Clicks the element that <paramref name="find"/> finds.</summary>
    public static void Press<TComponent>(this IRenderedComponent<TComponent> page, Func<IElement> find)
        where TComponent : IComponent =>
        page.InvokeAsync(() => find().Click()).GetAwaiter().GetResult();

    /// <summary>Waits for the field that <paramref name="selector"/> finds and changes its value.</summary>
    public static void Enter<TComponent>(this IRenderedComponent<TComponent> page, string selector, string value)
        where TComponent : IComponent
    {
        page.WaitForElement(selector);
        page.InvokeAsync(() => page.Find(selector).Change(value)).GetAwaiter().GetResult();
    }
}
