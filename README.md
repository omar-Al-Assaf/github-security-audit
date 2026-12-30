# Vanta

**Security Controls Assessment and Evidence Management Platform for GitHub Repositories**

Graduation Project I · Syrian Private University · 2026–2027

Vanta checks repository settings against a versioned policy. Each assessment retains the evidence behind its verdict. A reviewer can trace a finding, consider a proposed change and request another assessment after an operator changes GitHub settings. The planner does not apply the changes.

## Source and verification

This submission contains the application and test sources from development revision **e58e869**. The first seminar documents below describe the earlier design stage.

| Location | Responsibility |
|---|---|
| [Web](src/Vanta.Web) | Authentication, organisation workspace, assessments and reports |
| [Worker](src/Vanta.Worker) | Job processing, evidence collection and operation-level planning |
| [GitHub](src/Vanta.GitHub) | GitHub API access, target checks and control evaluation |
| [Persistence](src/Vanta.Persistence) | PostgreSQL schemas, job leases, publication, history and joint planning |
| [Tests](tests) | Evaluator, planner, persistence and application tests |
| [Deployment files](deploy) | PostgreSQL recovery scripts and nginx log configuration |

### Build and test

Use the .NET 10 SDK from the repository root.

~~~sh
dotnet build Vanta.slnx -c Release
dotnet test Vanta.slnx -c Release --no-build
~~~

For the full database suite, set VANTA_POSTGRES_TEST_CONNECTION to a **disposable local PostgreSQL** connection and VANTA_POSTGRES_PROVISION_TEST to 1 in the test process. Provisioning tests create databases and roles. Use an isolated cluster with the required privileges and supply credentials to child connections as well. Never point the suite at a shared or production database. Without this configuration some tests are skipped.

Running the application also requires a configured GitHub App, authentication credentials, separate database roles and application secrets. No live credentials or database dumps are included.

<div dir="rtl">

## السمينار الأول والتقرير المرحلي

النسخ المراجعة بتاريخ 28 أكتوبر 2026:

| الوثيقة | نسخة القراءة | النسخة القابلة للتعديل |
|---|---|---|
| السمينار الأول، 21 شريحة | [PDF](docs/seminar-1/GitHub_Security_Seminar_21_Slides.pdf) | [PowerPoint](docs/seminar-1/GitHub_Security_Seminar_21_Slides.pptx) |
| التقرير المرحلي الأول | [PDF](docs/seminar-1/GitHub_Security_Report_Part1.pdf) | [Word](docs/seminar-1/GitHub_Security_Report_Part1.docx) |

تتضمن ملاحظات PowerPoint شرحًا عربيًا أوسع للدراسات وللنقاط المعروضة. التقرير مكتوب بالإنجليزية، ويتضمن المعمارية ومسار التقييم ومخطط Gantt والمراجع.

## المواد البحثية

راجع [فهرس الدراسات ومذكرات المراجعة](docs/research/README.md). تتوافر المذكرات بصيغتي PDF وHTML، وتضم روابط المصادر الأصلية وحدود النتائج والأمثلة التعليمية.

نشتق المتطلبات والتصميم من فهم المشكلة والمقارنة بالأعمال السابقة، ونميّز في الوثائق بين المقترح والمنفذ والمتحقق منه.

</div>
