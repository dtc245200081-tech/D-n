FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Shared.Contracts/Shared.Contracts.csproj", "src/Shared.Contracts/"]
COPY ["src/Student.Web/Student.Web.csproj", "src/Student.Web/"]
RUN dotnet restore "src/Student.Web/Student.Web.csproj"

COPY ["src/Shared.Contracts/", "src/Shared.Contracts/"]
COPY ["src/Student.Web/", "src/Student.Web/"]
RUN dotnet publish "src/Student.Web/Student.Web.csproj" -c Release -o /app/publish /p:UseAppHost=false --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8085
USER $APP_UID
EXPOSE 8085
ENTRYPOINT ["dotnet", "Student.Web.dll"]
