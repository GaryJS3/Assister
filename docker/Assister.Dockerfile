FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY src/Assister/Assister.csproj src/Assister/
COPY src/Assister.Contracts/Assister.Contracts.csproj src/Assister.Contracts/
COPY tools/Assister.ServiceProbe/Assister.ServiceProbe.csproj tools/Assister.ServiceProbe/
# The SDK and runtime stages target the same Linux platform. Restore the probe
# and its project references for this runtime so neither output ships other OS assets.
RUN dotnet restore tools/Assister.ServiceProbe/Assister.ServiceProbe.csproj --use-current-runtime
COPY src/ src/
COPY bridge/satellite.proto bridge/
COPY tones/ tones/
ARG SOURCE_REVISION_ID
RUN dotnet publish src/Assister/Assister.csproj -c Release -o /app --no-restore \
    --use-current-runtime --no-self-contained -p:SourceRevisionId="$SOURCE_REVISION_ID"
RUN test -s /app/wwwroot/_framework/blazor.web.js
COPY tools/Assister.ServiceProbe/ tools/Assister.ServiceProbe/
COPY tools/Assister.VoiceBench/EndpointBenchmark.cs tools/Assister.VoiceBench/
RUN dotnet publish tools/Assister.ServiceProbe/Assister.ServiceProbe.csproj -c Release -o /probe --no-restore \
    --use-current-runtime --no-self-contained -p:SourceRevisionId="$SOURCE_REVISION_ID"
RUN for dir in /app /probe; do \
        test -s "$dir/libonnxruntime.so" && test -s "$dir/libe_sqlite3.so" && test ! -d "$dir/runtimes" || exit 1; \
    done
# Publishing can preserve owner-only permissions from a private build context.
# Normalize the published files before copying them into the runtime layers.
RUN chmod -R u=rwX,go=rX /app /probe

FROM mcr.microsoft.com/dotnet/aspnet:10.0
USER root
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
RUN mkdir /data && chown app:app /data
WORKDIR /app
ADD --chmod=0444 --checksum=sha256:2bb026316b14a660486a75b1733cd3fbab8c2fd0314dc9af7be49f8cca967e4f https://huggingface.co/pipecat-ai/smart-turn-v3/resolve/f766f81d3cfdf7737ac64aad813d91bbfd56bf93/smart-turn-v3.2-cpu.onnx /app/models/smart-turn-v3.2-cpu.onnx
COPY --chmod=0444 licenses/SMART-TURN.txt /app/models/LICENSE.txt
COPY --from=build /app .
COPY --from=build /probe /probe
RUN chmod 0755 /app/models
ENV ASPNETCORE_HTTP_PORTS=8080 Assister__DataPath=/data
USER app
RUN test -r /app/models/smart-turn-v3.2-cpu.onnx && \
    test -r /app/appsettings.json && test -r /app/Assister.dll && \
    test -r /probe/Assister.ServiceProbe.dll && \
    test -z "$(find /app /probe ! -readable -print -quit)"
EXPOSE 8080 8082
ENTRYPOINT ["dotnet", "Assister.dll"]
