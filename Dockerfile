FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY TerrariaBot.csproj .
RUN dotnet restore
COPY Program.cs .
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:9.0
WORKDIR /app
COPY --from=build /app .
ENV PORT=7860
ENV BOT_OWNER=
ENV BOT_HOST=127.0.0.1
ENV BOT_PORT=7777
CMD ["sh", "-c", "exec dotnet TerrariaBot.dll \"${BOT_HOST}\" \"${BOT_PORT}\" Kareem"]
