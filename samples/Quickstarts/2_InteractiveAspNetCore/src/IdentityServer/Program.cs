// Copyright (c) Brock Allen & Dominick Baier. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.


using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Hosting;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.SystemConsole.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Hosting;

namespace IdentityServer
{
    public class Program
    {
        // Static: a local would be collectable if Main ever stops blocking.
        private static IdpConfigPoller _configPoller;

        public static int Main(string[] args)
        {
            var info = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? "unknown";

            if (args.Any(a => a == "--version"))
            {
                Console.WriteLine($"OSCAR IdentityServer {info}");
                return 0;
            }

            try
            {
                IdpConfig.Current = IdpConfig.Load();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex is FormatException ? ex.Message : $"idp config: {ex.Message}");
                return 1;
            }

            if (args.Any(a => a == "--check-config"))
            {
                var cfg = IdpConfig.Current;
                Console.WriteLine($"config: {cfg.SourceFile ?? "defaults (no idp.ini / idp.conf)"}");
                Console.WriteLine($"url: {cfg.ServerUrl ?? "not set (launchSettings / ASPNETCORE_URLS)"}");
                Console.WriteLine($"redirect_uris: {cfg.RedirectUris.Count}");
                Console.WriteLine($"post_logout_redirect_uris: {cfg.PostLogoutRedirectUris.Count}");
                Console.WriteLine($"users: {string.Join(", ", cfg.Users.Keys)}");
                return 0;
            }

            // idp.ini's url wins over launchSettings' --urls arg and any
            // pre-set ASPNETCORE_URLS: the env var is the highest-precedence
            // Kestrel source, so set it and drop the arg (flag and value).
            if (IdpConfig.Current.ServerUrl != null)
            {
                var cleaned = new List<string>();
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--urls") { i++; continue; } // skip flag + value
                    if (args[i].StartsWith("--urls=")) continue;
                    cleaned.Add(args[i]);
                }
                args = cleaned.ToArray();
                Environment.SetEnvironmentVariable("ASPNETCORE_URLS", IdpConfig.Current.ServerUrl);
            }

            // Reset the log file on every (re)start of the service, before the
            // file sink opens it (an open file cannot be deleted on Windows).
            var logFile = "idp.log";
            if (File.Exists(logFile)) File.Delete(logFile);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
                .MinimumLevel.Override("System", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.AspNetCore.Authentication", LogEventLevel.Information)
                .Enrich.FromLogContext()
                .WriteTo.File(
                    "idp.log",
                    flushToDiskInterval: TimeSpan.FromSeconds(1))
                .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level}] {SourceContext}{NewLine}{Message:lj}{NewLine}{Exception}{NewLine}", theme: AnsiConsoleTheme.Code)
                .CreateLogger();

            _configPoller = new IdpConfigPoller(Directory.GetCurrentDirectory());

            try
            {
                Log.Information("OSCAR IdentityServer {Version}", info);
                Log.Information("Starting host...");
                CreateHostBuilder(args).Build().Run();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Host terminated unexpectedly.");
                return 1;
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .UseWindowsService()
                .UseSerilog()
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                    
                    // Configure Kestrel for high concurrency load testing
                    webBuilder.ConfigureKestrel(options =>
                    {
                        options.Limits.MaxConcurrentConnections = 1000;
                        options.Limits.MaxConcurrentUpgradedConnections = 1000;
                        options.Limits.MaxRequestBodySize = 10 * 1024 * 1024; // 10MB
                        options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
                        options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
                    });
                });
    }
}