namespace FleetBench.Api;

public static class FileEndpoints
{
    private const long MaxUploadBytes = 256L * 1024 * 1024;

    public static IEndpointRouteBuilder MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/files").RequireAuthorization();

        group.MapGet("", (string? kind, FileStore files) =>
        {
            var normalized = FileStore.NormalizeKind(kind);
            if (normalized is null)
            {
                return Results.BadRequest(new { error = "Unknown file kind. Use pxe, bios, or logs." });
            }

            return Results.Ok(new { files = files.List(normalized) });
        });

        group.MapGet("/download", (string? kind, string? name, FileStore files) =>
        {
            var normalized = FileStore.NormalizeKind(kind);
            if (normalized is null)
            {
                return Results.BadRequest(new { error = "Unknown file kind. Use pxe, bios, or logs." });
            }

            if (!FileStore.IsValidFileName(name))
            {
                return Results.BadRequest(new { error = "Invalid file name." });
            }

            var path = files.ResolvePath(normalized, name!);
            if (!File.Exists(path))
            {
                return Results.NotFound(new { error = "File not found." });
            }

            return Results.File(path, "application/octet-stream", fileDownloadName: name, enableRangeProcessing: true);
        });

        group.MapPost("/bios", async (HttpContext context, FileStore files, ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("FleetBench.Files");
            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(context.RequestAborted);
            }
            catch (InvalidDataException exception)
            {
                logger.LogWarning(exception, "Invalid multipart upload.");
                return Results.BadRequest(new { error = "Invalid multipart form data." });
            }

            var file = form.Files["file"];
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "Choose a BIOS file to upload." });
            }

            if (file.Length > MaxUploadBytes)
            {
                return Results.BadRequest(new { error = "BIOS file is too large." });
            }

            var name = file.FileName.Replace('\\', '/').Split('/').Last();
            if (!FileStore.IsValidFileName(name))
            {
                return Results.BadRequest(new { error = "Invalid file name." });
            }

            var destination = files.ResolvePath("bios", name);
            string? tempPath = null;
            try
            {
                files.EnsureRoot("bios");
                tempPath = destination + ".part-" + Guid.NewGuid().ToString("N");
                await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                {
                    await file.CopyToAsync(output, context.RequestAborted);
                }

                File.Move(tempPath, destination, overwrite: true);
                tempPath = null;
            }
            catch (IOException exception)
            {
                logger.LogWarning(exception, "Unable to store BIOS upload {FileName}.", name);
                return Results.Problem(title: "Unable to store BIOS file.", statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (UnauthorizedAccessException exception)
            {
                logger.LogWarning(exception, "Access denied storing BIOS upload {FileName}.", name);
                return Results.Problem(title: "Unable to store BIOS file.", statusCode: StatusCodes.Status500InternalServerError);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (IOException exception)
                    {
                        logger.LogWarning(exception, "Unable to remove partial BIOS upload {FileName}.", name);
                    }
                    catch (UnauthorizedAccessException exception)
                    {
                        logger.LogWarning(exception, "Access denied removing partial BIOS upload {FileName}.", name);
                    }
                }
            }

            return Results.Ok(new { name, sizeBytes = file.Length });
        }).AddEndpointFilter<AntiforgeryFilter>();

        return app;
    }
}
