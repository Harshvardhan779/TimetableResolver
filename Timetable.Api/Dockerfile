FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY TimetableSolver/TimetableSolver.csproj TimetableSolver/
COPY Timetable.Api/Timetable.Api.csproj Timetable.Api/
RUN dotnet restore Timetable.Api/Timetable.Api.csproj

COPY TimetableSolver/ TimetableSolver/
COPY Timetable.Api/ Timetable.Api/
RUN dotnet publish Timetable.Api/Timetable.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .
COPY .docs/ /app/.docs/

RUN mkdir -p /app/App_Data

ENV ASPNETCORE_URLS=http://+:5242 \
    Data__DocsPath=/app/.docs \
    Frontend__Origin=http://localhost:3000

EXPOSE 5242
ENTRYPOINT ["dotnet", "Timetable.Api.dll"]
