FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY DiscordGiveawayBot.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish DiscordGiveawayBot.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /app
ENV DOTNET_EnableDiagnostics=0
ENV PORT=8080
ENV DATA_PATH=/app/data/giveaways.json

COPY --from=build /app/publish ./
RUN mkdir -p /app/data

EXPOSE 8080

ENTRYPOINT ["dotnet", "DiscordGiveawayBot.dll"]
