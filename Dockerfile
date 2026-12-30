# syntax=docker/dockerfile:1.5

# The build stage always runs on the machine's own architecture and cross-compiles for the target one,
# because the .NET SDK doesn't support running under QEMU emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
ARG TARGETARCH
WORKDIR /source

# Restore in its own layer, so it's only redone when the dependencies change
COPY global.json ./
COPY PromStreamGateway.AspNetCore/PromStreamGateway.AspNetCore.csproj PromStreamGateway.AspNetCore/
RUN dotnet restore \
    ./PromStreamGateway.AspNetCore/PromStreamGateway.AspNetCore.csproj \
    -a "$TARGETARCH"

COPY PromStreamGateway.AspNetCore/ PromStreamGateway.AspNetCore/
RUN dotnet publish \
    ./PromStreamGateway.AspNetCore/PromStreamGateway.AspNetCore.csproj \
    -c Release \
    -a "$TARGETARCH" \
    --no-restore \
    -o /app

# The full image, not a chiseled one: health checks and entrypoint wrappers need sh and grep
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "PromStreamGateway.AspNetCore.dll"]
