FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Shared.Contracts/Shared.Contracts.csproj", "src/Shared.Contracts/"]
COPY ["src/Notification.Service/Notification.Service.csproj", "src/Notification.Service/"]
RUN dotnet restore "src/Notification.Service/Notification.Service.csproj"

COPY ["src/Shared.Contracts/", "src/Shared.Contracts/"]
COPY ["src/Notification.Service/", "src/Notification.Service/"]
RUN dotnet publish "src/Notification.Service/Notification.Service.csproj" -c Release -o /app/publish /p:UseAppHost=false --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8082
USER $APP_UID
EXPOSE 8082
ENTRYPOINT ["dotnet", "Notification.Service.dll"]
