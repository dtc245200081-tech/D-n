FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Shared.Contracts/Shared.Contracts.csproj", "src/Shared.Contracts/"]
COPY ["src/CourseCapacity.Service/CourseCapacity.Service.csproj", "src/CourseCapacity.Service/"]
RUN dotnet restore "src/CourseCapacity.Service/CourseCapacity.Service.csproj"

COPY ["src/Shared.Contracts/", "src/Shared.Contracts/"]
COPY ["src/CourseCapacity.Service/", "src/CourseCapacity.Service/"]
RUN dotnet publish "src/CourseCapacity.Service/CourseCapacity.Service.csproj" -c Release -o /app/publish /p:UseAppHost=false --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV GRPC_PORT=8081 \
    HTTP_PORT=8083
USER $APP_UID
EXPOSE 8081 8083
ENTRYPOINT ["dotnet", "CourseCapacity.Service.dll"]
