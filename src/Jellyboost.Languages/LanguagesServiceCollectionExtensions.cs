using Jellyboost.Abstractions;
using Jellyboost.Data;
using Jellyboost.Languages.Api;
using Jellyboost.Languages.Images;
using Jellyboost.Languages.Playback;
using Jellyboost.Languages.Tmdb;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyboost.Languages;

/// <summary>Registration of the per-user languages.</summary>
public static class LanguagesServiceCollectionExtensions
{
    /// <summary>
    /// Registers the per-user languages and wraps upstream's <see cref="IDtoService"/>, <see cref="IItemRepository"/> and
    /// <see cref="IItemCountService"/>. Must run <b>after</b> the server registered those (after <c>base.RegisterServices</c> in <c>CoreAppHost</c>). The
    /// controller and the scheduled task are found by the server in this assembly, which must be one of the assemblies with
    /// parts. Also adds the global filter that translates <c>/Search/Hints</c>, and offers the translated names to the other
    /// features (<see cref="IUserItemNames"/>, replacing the null one).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddJellyboostLanguages(this IServiceCollection services)
    {
        services.AddJellyboostData();
        services.TryAddSingleton<UserLanguageStore>();
        // replaces Discover's null default, registered before this (the last registration wins)
        services.AddSingleton<IUserMetadataLanguage>(sp => sp.GetRequiredService<UserLanguageStore>());
        services.TryAddSingleton<TranslationIndex>();
        services.TryAddSingleton<TranslationFetcher>();
        services.TryAddSingleton<ITmdbTranslationSource, TmdbTranslationClient>();
        services.TryAddSingleton<TranslationQueue>();
        services.TryAddSingleton<GenreIndex>();
        services.TryAddSingleton<SeasonNames>();
        services.TryAddSingleton<TranslatedNames>();
        services.Replace(ServiceDescriptor.Singleton<IUserItemNames>(sp => sp.GetRequiredService<TranslatedNames>()));
        services.TryAddSingleton<SearchHintsTranslationFilter>();
        services.Configure<MvcOptions>(o => o.Filters.AddService<SearchHintsTranslationFilter>());
        services.AddHostedService(sp => sp.GetRequiredService<TranslationQueue>());
        services.TryAddSingleton<ITmdbImageSource, TmdbImageClient>(); // images in other languages (src/Jellyboost.Languages/Images)
        services.TryAddSingleton<LanguageImageIndex>();
        services.TryAddSingleton<LanguageImageFetcher>();
        services.TryAddSingleton<LanguageImageTags>();
        services.AddHostedService<LanguageImageService>();
        services.TryAddSingleton<SubtitleLines>(); // the starting subtitle of every playback (src/Jellyboost.Languages/Playback)
        services.TryAddSingleton<TrackChoice>();
        services.AddHostedService<TrackChoiceService>();

        var version = typeof(LanguagesServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1";
        services.AddHttpClient(TmdbTranslationClient.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyboost-Languages/" + version);
        });

        Decorate<IDtoService>(services, (sp, inner) => new TranslatingDtoService(
            inner,
            sp.GetRequiredService<UserLanguageStore>(),
            sp.GetRequiredService<TranslationIndex>(),
            sp.GetRequiredService<GenreIndex>(),
            sp.GetRequiredService<SeasonNames>(),
            sp.GetRequiredService<LanguageImageTags>()));
        Decorate<IItemRepository>(services, (sp, inner) => new TranslatingItemRepository(
            inner,
            sp.GetRequiredService<UserLanguageStore>(),
            sp.GetRequiredService<TranslationIndex>(),
            sp.GetRequiredService<IDbContextFactory<JellyfinDbContext>>(),
            sp.GetRequiredService<ILogger<TranslatingItemRepository>>()));
        // 12.x counts items in its own service: keep the count in step with the translated list
        Decorate<IItemCountService>(services, (sp, inner) => new TranslatingItemCountService(
            inner,
            (TranslatingItemRepository)sp.GetRequiredService<IItemRepository>()));
        return services;
    }

    /// <summary>Replaces the last registration of <typeparamref name="T"/> by a wrapper around the instance it would build.</summary>
    private static void Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, T> wrap)
        where T : class
    {
        var inner = services.LastOrDefault(d => d.ServiceType == typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} is not registered yet: call AddJellyboostLanguages after the server's own registrations.");
        services.Remove(inner);
        services.Add(ServiceDescriptor.Describe(typeof(T), sp => wrap(sp, (T)Build(sp, inner)), inner.Lifetime));
    }

    private static object Build(IServiceProvider sp, ServiceDescriptor descriptor)
        => descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
}
