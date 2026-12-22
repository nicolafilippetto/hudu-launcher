using Launcher.Server.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Launcher.Server.Pages;

/// <summary>
/// Sulle pagine di amministrazione: le operazioni (POST) chiedono una conferma d'identità recente
/// (<see cref="IdentityConfirmation"/>). Senza elenchi vale per tutte, così un'operazione aggiunta in futuro
/// è protetta anche se ci si dimentica di indicarla.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RequiresConfirmationAttribute : Attribute, IPageFilter
{
    /// <summary>Solo queste operazioni (vuoto = tutte).</summary>
    public string[] Only { get; init; } = [];

    /// <summary>Tutte tranne queste.</summary>
    public string[] Except { get; init; } = [];

    public void OnPageHandlerSelected(PageHandlerSelectedContext context)
    {
    }

    public void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        var method = context.HttpContext.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || context.HandlerMethod is null)
        {
            return;
        }

        if (!Applies(context.HandlerMethod.Name ?? "") || IdentityConfirmation.IsValid(context.HttpContext.User, DateTimeOffset.UtcNow))
        {
            return;
        }

        var page = (LauncherPageModel)context.HandlerInstance;
        // Direttamente in TempData: fermandosi qui, la proprietà della pagina non verrebbe salvata.
        page.TempData[nameof(LauncherPageModel.FlashError)] = "Operazione non eseguita: prima conferma la tua identità, poi ripetila.";
        context.Result = new LocalRedirectResult(page.ConfirmUrl());
    }

    public void OnPageHandlerExecuted(PageHandlerExecutedContext context)
    {
    }

    private bool Applies(string handler) =>
        Only.Length > 0
            ? Only.Contains(handler, StringComparer.OrdinalIgnoreCase)
            : !Except.Contains(handler, StringComparer.OrdinalIgnoreCase);
}
