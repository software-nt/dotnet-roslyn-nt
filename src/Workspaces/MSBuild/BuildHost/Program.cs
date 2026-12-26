// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Shared.Utilities;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.MSBuild;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        StandardHandleInheritance.SetStandardHandlesInheritable(false);

        // Note: we should limit the data passed through via command line strings, and pass information through IBuildHost.ConfigureGlobalState whenever possible.
        // This is because otherwise we might run into escaping issues, or command line length limits.

        var logger = new BuildHostLogger(Console.Error);

        if (args is not [var pipeName, var cultureName])
        {
            logger.LogCritical($"Expected arguments: <pipe name> <culture>");
            return -1;
        }

        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
        }
        catch (CultureNotFoundException)
        {
            // We couldn't find the culture, log a warning and fallback to the OS configured value.
            logger.LogWarning($"Culture '{cultureName}' was not found, falling back to OS culture");
        }

        logger.LogInformation($"BuildHost Runtime Version: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

        RpcServer server;
        AbstractBuildHost buildHost;

#if !NETFRAMEWORK
        if (pipeName == "--stdio")
        {
            // Win95/98 have anonymous child pipes but no named-pipe servers.
            // Keep RPC separate from managed task output and console input.
            var input = Console.OpenStandardInput();
            var output = Console.OpenStandardOutput();
            Console.SetIn(TextReader.Null);
            Console.SetOut(Console.Error);
            server = new RpcServer(input, output);
            buildHost = new NetCoreBuildHost(logger, server);
        }
        else
        {
            var pipeServer = NamedPipeUtil.CreateServer(pipeName, PipeDirection.InOut);
            await pipeServer.WaitForConnectionAsync().ConfigureAwait(false);
            server = new RpcServer(pipeServer);
            buildHost = new NetCoreBuildHost(logger, server);
        }
#else
        var pipeServer = NamedPipeUtil.CreateServer(pipeName, PipeDirection.InOut);
        await pipeServer.WaitForConnectionAsync().ConfigureAwait(false);

        if (PlatformInformation.IsRunningOnMono)
        {
            server = new RpcServer(pipeServer);
            buildHost = new MonoBuildHost(logger, server);
        }
        else
        {
            (buildHost, server) = NetFrameworkBuildHost.Create(logger, pipeServer);
        }
#endif

        var targetObject = server.AddTarget(buildHost);
        Contract.ThrowIfFalse(targetObject == 0, "The first object registered should have target 0, which is assumed by the client.");

#if !NETFRAMEWORK
        if (pipeName == "--stdio")
        {
            // Give the parent the same bounded startup boundary as pipe connect.
            using var ready = new StreamWriter(Console.OpenStandardOutput(), JsonSettings.StreamEncoding, bufferSize: 1024, leaveOpen: true);
            await ready.WriteLineAsync("MSBUILD_BUILDHOST_READY").ConfigureAwait(false);
            await ready.FlushAsync().ConfigureAwait(false);
        }
#endif
        await server.RunAsync().ConfigureAwait(false);

        logger.LogInformation("RPC channel closed; process exiting.");

        return 0;
    }
}
