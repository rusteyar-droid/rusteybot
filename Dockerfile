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
CMD ["dotnet", "TerrariaBot.dll", "168.119.78.155", "20225", "RusteyBot"]
