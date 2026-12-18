using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ICU4N.Util;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Wholphin.Configuration;
using Jellyfin.Plugin.Wholphin.Models;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wholphin.Api;

/// <summary>
/// API endpoints for Wholphin.
/// </summary>
[ApiController]
[Authorize]
[Route("wholphin")]
public class WholphinController : ControllerBase
{
    private readonly ILogger<WholphinController> logger;
    private readonly ILoggerFactory loggerFactory;
    private readonly IAuthorizationContext authorizationContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="WholphinController"/> class.
    /// </summary>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="authorizationContext">Identifies the caller of a request.</param>
    public WholphinController(
        ILoggerFactory loggerFactory,
        IAuthorizationContext authorizationContext
    )
    {
        this.loggerFactory = loggerFactory;
        this.authorizationContext = authorizationContext;
        logger = loggerFactory.CreateLogger<WholphinController>();
    }

    [AllowAnonymous]
    [HttpGet("public")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Public()
    {
        // TODO return version?
        return Ok();
    }

    [Authorize]
    [HttpGet("homesettings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<HomePageSettings>> GetHomeSettings(
        [FromServices] ILibraryManager libraryManager
    )
    {
        var config = WholphinPlugin.Instance!.Configuration;
        var settings = config.HomeConfig.HomePageSettings;
        if (settings != null)
        {
            // var options = new JsonSerializerOptions {
            //   PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            //   DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // };
            // return new JsonResult(settings, options);
            var auth = await authorizationContext
                .GetAuthorizationInfo(HttpContext)
                .ConfigureAwait(false);
            return new HomePageSettings
            {
                Version = settings.Version,
                Rows = settings
                    .Rows.Select(row =>
                        HasRange(row) && row is ByParent byParent
                            ? ToSeasonalRow(byParent, libraryManager, auth.User)
                            : IsActive(row) ? row : null
                    )
                    .OfType<HomeRowConfig>()
                    .ToArray(),
            };
        }
        else
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the items of a home row with a date range, or no items while it is out of season.
    /// </summary>
    /// <param name="parentId">The library, collection or playlist of the configured row.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <returns>A redirect to the row's items, or an empty result, which Wholphin hides.</returns>
    [Authorize]
    [HttpGet("seasonalrow")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<QueryResult<BaseItemDto>>> GetSeasonalRow(
        [FromQuery, Required] Guid parentId,
        [FromServices] ILibraryManager libraryManager
    )
    {
        var auth = await authorizationContext
            .GetAuthorizationInfo(HttpContext)
            .ConfigureAwait(false);
        if (auth.User is null)
        {
            return Unauthorized();
        }

        Response.Headers.CacheControl = "no-store";
        var row = WholphinPlugin
            .Instance!.Configuration.HomeConfig.HomePageSettings?.Rows.OfType<ByParent>()
            .FirstOrDefault(r => r.ParentId == parentId && HasRange(r) && IsActive(r));
        if (
            row is null
            || parentId == Guid.Empty
            || libraryManager.GetItemById<BaseItem>(parentId, auth.User) is null
        )
        {
            return new QueryResult<BaseItemDto>();
        }

        var query = new QueryBuilder
        {
            { "userId", auth.User.Id.ToString() },
            { "parentId", parentId.ToString() },
            { "recursive", row.Recursive ? "true" : "false" },
            { "limit", "25" },
            { "fields", "Overview,CanDelete" },
        };
        if (row.Sort is { } sort)
        {
            var byName = sort.Sort is ItemSortBy.Random or ItemSortBy.SortName;
            query.Add("sortBy", byName ? $"{sort.Sort}" : $"{sort.Sort},{ItemSortBy.SortName}");
            query.Add(
                "sortOrder",
                byName ? $"{sort.Direction}" : $"{sort.Direction},{SortOrder.Ascending}"
            );
        }
        return Redirect($"{Request.PathBase}/Items{query}");
    }

    private static bool HasRange(HomeRowConfig row) => !string.IsNullOrWhiteSpace(row.Range);

    // Wholphin loads the layout once and can save its own copy of it, which drops the range. It
    // does fetch a row's items on every home refresh, so that is where the date is checked.
    private CustomEndpoint? ToSeasonalRow(ByParent row, ILibraryManager libraryManager, User? user)
    {
        if (!row.TryGetDateRange(out _, out _))
        {
            logger.LogWarning("Skipping home row with invalid date range: {Range}", row.Range);
            return null;
        }

        var parent =
            row.ParentId == Guid.Empty
                ? null
                : libraryManager.GetItemById<BaseItem>(row.ParentId, user);
        return parent is null
            ? null
            : new CustomEndpoint
            {
                Title = parent.Name,
                Endpoint = $"{Request.PathBase}/wholphin/seasonalrow",
                Query = [new() { Key = "parentId", Value = row.ParentId.ToString() }],
                ViewOptions = row.ViewOptions,
            };
    }

    private bool IsActive(HomeRowConfig row)
    {
        if (!HasRange(row))
        {
            return true;
        }

        if (!row.TryGetDateRange(out var start, out var end))
        {
            logger.LogWarning("Skipping home row with invalid date range: {Range}", row.Range);
            return false;
        }

        var now = DateTime.Today;
        var today = new DateTime(2000, now.Month, now.Day);
        return start <= end
            ? start <= today && today <= end
            : start <= today || today <= end;
    }

    [HttpGet("config")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetConfig()
    {
        var config = WholphinPlugin.Instance!.Configuration;
        return Ok(config);
    }

    [HttpGet("config/home")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<Response> GetHomeSettingsConfig()
    {
        var config = WholphinPlugin.Instance!.Configuration;
        var settings = config.HomeConfig.HomePageSettings;
        if (settings != null)
        {
            var result = WholphinPlugin.YamlSerializer.Serialize(settings);
            return new Response { Result = result };
        }
        else
        {
            return new Response { };
        }
    }

    [HttpPost("config/home")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<Response> SaveHomeSettingsConfig([FromBody, Required] ConfigValue config)
    {
        HomePageSettings p;
        try
        {
            p = WholphinPlugin.YamlDeserializer.Deserialize<HomePageSettings>(config.Value);
            p?.ValidateRanges();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error parsing");
            return BadRequest(e.Message);
        }
        var toSave = WholphinPlugin.Instance!.Configuration;
        toSave.HomeConfig.HomePageSettings = p;
        WholphinPlugin.Instance.UpdateConfiguration(toSave);
        return Ok();
    }

    /// <summary>
    /// Gets the Seerr settings for the calling client. A <c>JellyfinToken</c> login is answered
    /// with an <c>ApiKey</c> login holding the caller's own Jellyfin access token.
    /// </summary>
    /// <returns>The Seerr settings, or 404 when no Seerr server is configured.</returns>
    [Authorize]
    [HttpGet("seerrsettings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SeerrConfig>> GetSeerrSettings()
    {
        var seerr = WholphinPlugin.Instance!.Configuration.SeerrConfig;
        if (string.IsNullOrWhiteSpace(seerr.ServerUrl))
        {
            return NotFound();
        }
        if (seerr.Login?.Type != SeerrLoginType.JellyfinToken)
        {
            return seerr;
        }

        var auth = await authorizationContext
            .GetAuthorizationInfo(HttpContext)
            .ConfigureAwait(false);
        if (auth.IsApiKey)
        {
            return Forbid();
        }
        if (!auth.IsAuthenticated || auth.User is null || !auth.HasToken)
        {
            return Unauthorized();
        }

        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        return new SeerrConfig
        {
            Version = seerr.Version,
            ServerUrl = seerr.ServerUrl,
            Login = new SeerrLogin { Type = SeerrLoginType.ApiKey, ApiKey = auth.Token },
        };
    }

    [HttpGet("config/seerr")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<Response> GetSeerrSettingsConfig()
    {
        var seerr = WholphinPlugin.Instance!.Configuration.SeerrConfig;
        var result = WholphinPlugin.YamlSerializer.Serialize(seerr);
        return new Response { Result = result };
    }

    [HttpPost("config/seerr")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<Response> SaveSeerrSettingsConfig([FromBody, Required] ConfigValue config)
    {
        SeerrConfig s;
        try
        {
            s = WholphinPlugin.YamlDeserializer.Deserialize<SeerrConfig>(config.Value);
            WholphinPlugin.Instance!.Configuration.HomeConfig?.HomePageSettings?.ValidateRanges();
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error parsing seerr settings");
            return BadRequest(e.Message);
        }
        var toSave = WholphinPlugin.Instance!.Configuration;
        toSave.SeerrConfig = s;
        WholphinPlugin.Instance.UpdateConfiguration(toSave);
        return Ok();
    }
}

public class ConfigValue
{
    public string Value { get; set; } = default!;
}

public class Response
{
    public string? Error { get; set; } = null;
    public string? Result { get; set; } = null!;
}
