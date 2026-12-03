# Wrapper CRM

Arquitectura inicial del proyecto basada en los documentos de `Project_Context\`:

- **Frontend:** React + Vite + TypeScript
- **Backend:** ASP.NET Core 9 + SQLite
- **Auth:** Google Sign-In validado por el backend
- **Persistencia:** usuarios, análisis guardados y estado de suscripción/VIP
- **Procesamiento del chat:** client-side. La única excepción son las métricas Pro con IA, que envían al backend solo lo que el usuario autorizó (ver más abajo)
- **IA:** Google AI Studio (Gemini), llamado siempre desde el backend para que la API key nunca llegue al navegador

## Estructura

- `frontend\` — app web, parser de export de WhatsApp y dashboard de métricas
- `frontend\seo\` — páginas de contenido (guías, métricas, preguntas), sitemap y robots.txt: ver **[SEO.md](SEO.md)**
- `backend\` — API, login con Google, JWT, SQLite y guardado de análisis
- `backend.Tests\` — pruebas de los servicios y de los 23 endpoints
- `Project_Context\` — especificación funcional y técnica fuente

## Tests

Corren solos en cada pull request (ver `.github\workflows\tests.yml`). A mano:

```bash
cd frontend && npm test
```

```bash
dotnet test Wrapper.sln
```

Cómo está armada la suite, qué umbrales de cobertura se exigen y qué desfasajes contra la
especificación destaparon las pruebas: **[TESTING.md](TESTING.md)**.

## Configurar Google Login

1. Crear un proyecto en Google Cloud.
2. Habilitar **Google Identity Services / OAuth**.
3. Crear un **OAuth Client ID** de tipo **Web application**.
4. Configurar como origen autorizado:
   - `http://localhost:5173`
5. Copiar el client ID generado.

## Configurar el backend

1. Abrí `backend\appsettings.Development.json`.
2. Reemplazá:
   - `GoogleAuth:AllowedAudience` por tu **Google Web Client ID**
   - `AdminSeed:Email` por **tu cuenta de Google real**
3. Ese email se sembrará como **admin VIP** y, cuando ingreses con Google usando esa cuenta, tendrás acceso VIP completo.

## Configurar el frontend

`frontend\.env` no viaja en el repo (está en `.gitignore`, junto con el resto de los
`.env*`), así que hay que crearlo a mano con:

```
VITE_API_URL=http://localhost:5175
VITE_GOOGLE_CLIENT_ID=<el mismo Google Web Client ID usado en el backend>
```

En producción, el origen público del sitio (sin barra final, p. ej. `https://vistazo.app`)
sale de `VITE_SITE_URL` y, si no está, del dominio de producción que Vercel expone en cada
build (`VERCEL_PROJECT_PRODUCTION_URL`): en Vercel no hace falta definir nada, y conectar un
dominio propio lo actualiza solo.

> El origen público es la base del SEO. `seo/plugin.ts` lo usa para reemplazar el marcador
> `__SITE_URL__` de `index.html` (canónica, vista previa al pegar un link en WhatsApp y datos
> estructurados, que piden URLs absolutas) y para generar el sitemap, el `robots.txt` y las
> páginas de contenido. Vacío (el default en local) las rutas quedan relativas y la canónica
> se omite. Qué hay hecho, qué falta hacer a mano y por qué está así: **[SEO.md](SEO.md)**.

## Configurar Google AI Studio (métricas con IA)

Dos métricas Pro — **Detector de Red Flags** y **El Tono Picante** — se apoyan en filtros de
palabras que producen falsos positivos ("la comida estaba caliente" no es un mensaje subido
de tono). La IA revisa esos mensajes ya marcados y descarta los que no corresponden. Red
Flags, además, deja que la IA lea los últimos 5.000 mensajes del chat y algunos tramos
anteriores para encontrar lo que ninguna palabra marcó (la lectura se explica en "Cómo se
controla el gasto").

1. Entrar a [Google AI Studio](https://aistudio.google.com/) con tu cuenta de Google.
2. Crear una **API key** (menú *Get API key*).
3. Cargarla **fuera del repo**, con user secrets:

```bash
cd backend && dotnet user-secrets set "GoogleAi:ApiKey" "TU_API_KEY"
```

   O, si preferís variables de entorno, `GoogleAi__ApiKey`.

> No la pongas en `appsettings.json` ni en `appsettings.Development.json`: esos archivos
> están trackeados por git.

El resto de la configuración vive en `backend\appsettings.json`, bajo `GoogleAi`:

| Clave | Default | Para qué sirve |
| --- | --- | --- |
| `Model` | `gemini-3.1-flash-lite` | Modelo a usar. Google da de baja modelos viejos para keys nuevas cada tanto (a nosotros nos pasó con `gemini-2.5-flash-lite`, ver nota en `GoogleAiOptions.cs`); si empieza a fallar con 404, pedí `GET /v1beta/models` con tu key y elegí otro `-lite` no-preview de la lista. |
| `MaxSnippetsPerMetric` | `300` | Techo de fragmentos por chat y métrica. Es el freno principal de gasto. |
| `BatchSize` | `40` | Fragmentos por llamada. |
| `RetryCooldownSeconds` | `120` | Espera antes de poder reintentar una métrica que falló. |
| `ThinkingBudget` | `0` | Desactiva los tokens de razonamiento. Poner `-1` si el modelo elegido rechaza el campo. |

### Cómo se controla el gasto

- **Sin Pro no hay llamada.** El endpoint rechaza al usuario antes de armar cualquier prompt.
- **Sin consentimiento tampoco.** El usuario Pro tiene que autorizarlo una vez.
- **Una vez por chat.** El veredicto se guarda en la tabla `AiMetricResults` y se reutiliza
  para siempre; volver a subir el mismo export no cuesta nada.
- **Solo viaja lo que hace falta, y con permiso.** Los mensajes que pasaron el filtro de
  palabras, recortados a 50 palabras alrededor de la palabra clave, con un par de líneas de
  contexto; para Red Flags, además, los últimos 5.000 mensajes y hasta 100 tramos calientes
  de lo anterior, en líneas numeradas y partidos en pedidos de a 2.000 líneas
  (`redflags-scan-N`). Siempre con los nombres reemplazados por letras.
- **La lectura no se guarda.** De la lectura el servidor conserva lo que contestó la IA y un
  hash de lo que se le preguntó; el texto no. Reintentar una parte fallada es mandarla de
  nuevo desde el navegador.
- **Las muestras van de lo más reciente a lo más antiguo.** Si el cupo se acaba antes que
  el chat, quedan afuera los mensajes viejos. Vale para todas las métricas con IA.

## Configurar Mercado Pago (suscripciones)

Plan único: **$7.800 ARS por mes**, con **1 semana de prueba gratis** para la primera
suscripción.

El checkout **crea una suscripción propia para cada pagador** y lo manda a la página
alojada de Mercado Pago a autorizarla:

1. `POST /api/subscription/checkout` llama a
   [`POST /preapproval`](https://www.mercadopago.com.ar/developers/es/reference/subscriptions/_preapproval/post)
   con `status: "pending"`, `payer_email`, `back_url`, el `auto_recurring` (con
   `free_trial` cuando corresponde) y —lo importante— `external_reference` con el id de
   la fila local.

   > **`free_trial` no está documentado para suscripciones sin plan**: la referencia de
   > `POST /preapproval` no lo lista, sólo `/preapproval_plan`. Si Mercado Pago lo ignorara,
   > se le cobraría el día uno a quien le prometimos la semana gratis. Por eso el panel admin
   > (Sistema → Integraciones → **Prueba gratis en Mercado Pago**, `FreeTrialProbe`) relee de
   > Mercado Pago el último checkout real abierto con prueba y marca error si no la guardó.
   > Mirarlo después del primer checkout con prueba en producción.

   El `payer_email` **no es un dato de contacto**: Mercado Pago solo deja autorizar el
   preapproval a la cuenta que tiene exactamente ese mail, y a cualquier otra la rebota
   en su propia página ("Tu e-mail no coincide con el de la suscripción"). Por eso **no se
   adivina con el mail de Google**: la primera vez, el botón de la tarjeta del plan
   despliega un cartel que pide el mail de la cuenta de Mercado Pago (vacío, sin
   autocompletar) y el mismo botón sigue a Mercado Pago con él. El mail queda guardado en
   la cuenta (`Users.MercadoPagoEmail`) apenas Mercado Pago acepta abrir el checkout, y
   también en la fila (`PayerEmail`); de ahí en más la tarjeta del plan lo muestra al lado
   del botón, con un "Cambiar". Una cuenta que ya tuvo una suscripción que corrió (prueba
   empezada o mes cobrado) hereda el mail de esa suscripción y no ve el cartel: la vista
   general (`GET /api/subscription`) lo devuelve como `mercadoPagoEmail`. El servidor no
   tiene último recurso: sin mail en el pedido ni en la cuenta responde
   `400 payer_email_required` en vez de usar el de Google, y la pantalla abre el cartel.
   Si se pide el checkout con el mismo mail, se retoma el que ya estaba abierto. Si se
   pide con otro, el anterior se cancela en Mercado Pago y se abre uno nuevo, así nunca
   hay dos que se puedan pagar a la vez. Un checkout sin terminar también ofrece "Pagar
   con otro mail" desde el cartel de estado. Los campos donde se escribe el mail traen un
   «?» adentro, a la derecha: abre un video de 6 segundos
   (`frontend/public/ayuda/mercadopago-mail.mp4`) que muestra dónde se ve ese mail en la
   app de Mercado Pago, en un modal en escritorio y en una hoja inferior en teléfono
   (`MailHelpModal` y `MailHelpSheet`). La receta para optimizar un video nuevo está en
   `frontend/src/lib/mailHelpVideo.ts`.
2. Mercado Pago devuelve el `id` del preapproval y un `init_point`. El id se guarda
   **antes** de mandar a nadie a pagar; el navegador va al `init_point`.
3. El pagador autoriza en la página de Mercado Pago y el preapproval pasa de `pending` a
   `authorized`. La notificación llega por webhook, y la app ya sabe a qué fila
   corresponde.

**Por qué así, y por qué antes quedaba todo en "pendiente".** El camino anterior mandaba a
todos al `init_point` compartido del *plan*. Ese link es anónimo: Mercado Pago crea la
suscripción de su lado con un id que nunca vemos y sin `external_reference`, así que lo
único que quedaba para volver a la fila local era el **mail de la cuenta de Mercado Pago
del pagador** — que muy seguido no es el mismo Gmail con el que se logueó en Vistazo.
Cuando difieren, ni el webhook ni la sincronización pueden vincularlos: la tarjeta se
cobra y la app dice "pendiente" para siempre.

> **Nota sobre el 404 `"Card token service not found"`.** Ese error aparecía al usar
> `POST /preapproval` con `card_token_id` (el flujo *authorized*, el del Card Payment
> Brick embebido). Este flujo **no manda ningún card token** —la tarjeta se carga del lado
> de Mercado Pago— así que no lo toca. La suscripción con plan asociado sí exige
> `card_token_id` + `status: "authorized"`, y por eso el trial va declarado por
> suscripción en vez de por plan.

Si `POST /preapproval` es rechazado, **el checkout no abre** y el pagador no es cobrado. No
hay segundo camino a propósito: antes caía al link del plan compartido, que es anónimo —
Mercado Pago cobraba igual y creaba la suscripción del lado suyo con un id que nunca
veíamos y sin `external_reference`, así que nada la vinculaba de vuelta. El pagador miraba
"pendiente" mientras le debitaban todos los meses, y desde acá no se podía ni cancelar. El
motivo exacto del rechazo queda en el log:

```
Mercado Pago POST /preapproval failed with 400: {"message":"...","status":400}
```

Los dos que se ven en la práctica: `Both payer and collector must be real or test users`
—el mail del pagador y la cuenta vendedora son uno real y otro de prueba, o son la misma
cuenta, que es lo que pasa al probar con el mail propio— y un `back_url` que Mercado Pago
no acepta.

### 1. Credenciales (ya cargadas para pruebas)

Las credenciales de **test** que pasaste ya están en el repo, listas para probar:

- Backend (`backend\appsettings.Development.json`, sección `MercadoPago`): `AccessToken`
  y `PublicKey`.
- Frontend: nada. La tarjeta se carga en la página de Mercado Pago, así que el
  navegador no necesita ninguna credencial suya. (`VITE_MERCADO_PAGO_PUBLIC_KEY` en
  `frontend\.env` quedó del checkout embebido anterior y ya no se lee.)

Para pasar a producción:

```bash
cd backend
dotnet user-secrets set "MercadoPago:AccessToken" "APP_USR-..."
dotnet user-secrets set "MercadoPago:WebhookSecret" "..."
```

> Igual que la key de IA: el **access token** y el **webhook secret** no van en
> `appsettings.json` ni en `appsettings.Development.json` cuando son de producción —
> esos archivos están trackeados por git. Los de test sí quedaron ahí porque no mueven
> plata real. Con variables de entorno los nombres son `MercadoPago__AccessToken` y
> `MercadoPago__WebhookSecret`.

Apenas el backend arranca, avisa qué credenciales está usando:

```
info: Payments[0] Mercado Pago ready (test credentials): 7800 ARS every 1 months, 7 days free trial.
```

> **No te fíes de ese "test/production": `APP_USR-` no distingue nada.** Un usuario de
> prueba creado en el panel tiene su propia aplicación, y su access token empieza con
> `APP_USR-` igual que uno de producción. Sólo las credenciales de *tu propia app* en modo
> prueba empiezan con `TEST-`, y es lo único que ese cartel detecta. Para saber de verdad
> de quién es un token:
>
> ```bash
> curl -s https://api.mercadopago.com/users/me -H "Authorization: Bearer TU_TOKEN" | grep -o '"nickname":"[^"]*"'
> ```
>
> Un nickname `TESTUSER…` es un usuario de prueba. Esto importa porque un vendedor de
> prueba **rechaza todo pagador real** con `400 Both payer and collector must be real or
> test users`, y el error no dice cuál de los dos está mal.

### 2. Cuentas y tarjetas de prueba

Para simular compradores reales en el sandbox de Mercado Pago (por ejemplo, si probás el
checkout desde el propio sitio de Mercado Pago en vez de por API):

| Rol | User ID | Usuario | Contraseña | Código de verificación |
| --- | --- | --- | --- | --- |
| Comprador | `3587267080` | `TESTUSER3495729252306500887` | `avlnIQqBTf` | `267080` |
| Vendedor | `3587267082` | `TESTUSER4000554943837637660` | `eiukCdxpbt` | `267082` |

> **Para ejercitar el checkout entero contra el vendedor de prueba hace falta
> `MercadoPago:TestPayerEmail`.** El `payer_email` que manda el checkout es el mail que
> escribió la persona, y ése es un pagador *real*: contra un vendedor de prueba
> Mercado Pago lo rechaza con `400 Both payer and collector must be real or test users`.
> El mail del comprador de prueba es un `@testuser.com` generado, con el que no se puede
> entrar por Google, así que se pasa por configuración:
>
> ```bash
> dotnet user-secrets set "MercadoPago:TestPayerEmail" "test_user_...@testuser.com"
> ```
>
> El mail exacto está en el panel de Mercado Pago (Tus integraciones → tu app → Cuentas de
> prueba), o pidiéndolo por API con el token del vendedor:
> `curl -s https://api.mercadopago.com/users/test_user -H "Authorization: Bearer ..."`.
>
> **Vaciala antes de cobrar de verdad.** Mientras esté puesta, *todos* los checkouts se
> abren a nombre de ese pagador, no del cliente. Para que no se olvide, mientras tenga
> valor la app muestra un cartel ámbar fijo arriba de todas las pantallas, con el mail que
> está recibiendo los checkouts y **sin forma de cerrarlo** — un aviso que se descarta es
> un aviso que se olvida, que es justo lo que hay que evitar acá. El backend además lo
> grita al arrancar.

Tarjetas de prueba (Argentina):

| Tarjeta | Número | Código de seguridad | Vencimiento |
| --- | --- | --- | --- |
| Mastercard | `5031 7557 3453 0604` | `123` | `11/30` |
| Visa | `4509 9535 6623 3704` | `123` | `11/30` |
| American Express | `3711 803032 57522` | `1234` | `11/30` |
| Mastercard Débito | `5287 3383 1025 3304` | `123` | `11/30` |
| Visa Débito | `4002 7686 9439 5619` | `123` | `11/30` |

El **nombre del titular** simula el resultado del pago (DNI `12345678` donde aplica).
Vale la pena probar `CONT` en particular: es el que reproduce el estado pendiente que la
pantalla ahora explica en vez de sólo nombrar.

| Nombre del titular | Resultado |
| --- | --- |
| `APRO` | Pago aprobado |
| `CONT` | Pendiente de pago |
| `CALL` | Rechazado — necesita validación |
| `FUND` | Rechazado — importe insuficiente |
| `SECU` | Rechazado — código de seguridad inválido |
| `EXPI` | Rechazado — problema con el vencimiento |
| `FORM` | Rechazado — error de formulario |
| `OTHE` | Rechazado — error general |

### 3. Webhook (necesario para que el acceso se otorgue solo)

Sin esto, el bloqueo de arriba aparte, **nadie recibiría el acceso Pro automáticamente**
apenas se resuelva — vos tendrías que activarlo a mano por cada pago. En el
[panel de Mercado Pago](https://www.mercadopago.com.ar/developers/panel) → tu aplicación
→ **Webhooks**, registrá la URL pública:

```
https://TU-DOMINIO-DE-LA-API/api/webhooks/mercadopago
```

> ⚠️ **Tiene que ser el dominio de la API, no el del sitio.** El frontend está en Vercel
> con un rewrite que manda *cualquier* ruta desconocida a `index.html`, así que
> `https://vistazo.app/api/webhooks/mercadopago` contesta **200 con el HTML de la app**.
> Mercado Pago ve un 200, marca la entrega como exitosa y no reintenta nunca — el panel
> queda todo en verde mientras del otro lado no se procesa nada. Es la forma más
> silenciosa que tiene esto de fallar. Para descartarla en dos segundos está
> `GET /api/subscription/diagnostics` (ver abajo).

Suscribite a **los tres** eventos:

| Evento en el panel | Topic | Para qué |
| --- | --- | --- |
| Suscripciones | `subscription_preapproval` | La suscripción cambió de estado (`pending` → `authorized`, pausada, cancelada). |
| Pagos de suscripción | `subscription_authorized_payment` | Cada cobro programado del ciclo. |
| **Pagos** | `payment` | El movimiento de plata en sí. |

> ⚠️ **`payment` no es opcional.** La documentación de Mercado Pago pide habilitarlo junto
> a los otros dos, y para un **primer cobro suele ser la única notificación que llega**.
> Además es el único que trae `status_detail`, que es lo que permite decir *por qué* un
> pago está pendiente (`pending_contingency`, `pending_challenge`, `cc_rejected_…`) en vez
> de repetir la palabra "pendiente". Tenerlo apagado es la causa más común de una
> suscripción pagada que se queda colgada.

Copiá la **clave secreta** que muestra el panel y guardala como
`MercadoPago:WebhookSecret`.

> Sin ese secreto **toda notificación se rechaza con 401** y ninguna suscripción llega a
> activarse. Es a propósito: un webhook sin firma verificada es un endpoint público que
> reparte acceso pago a quien adivine la URL.

Para probar en local, exponé el puerto 5175 con un túnel (ngrok, Cloudflare Tunnel) y usá
esa URL.

**Aun así el webhook no es un punto único de falla.** Cuatro cosas lo cubren, de más rápida
a más lenta:

1. Al volver del checkout, `/suscripcion` re-consulta sola unas cinco veces (3 s, 6 s, 12 s,
   24 s, 48 s) hasta que el estado deja de ser "pendiente".
2. **Abrir la pantalla de cuenta con un pago pendiente vuelve a preguntarle a Mercado
   Pago** si la última consulta tiene más de 20 segundos. Es la red que faltaba: quien pagó
   y no volvió por el `back_url` entra a la app y lo primero que hace la app es ir a
   fijarse, en vez de mostrarle un "pendiente" guardado de antes.
3. **Volver a la pestaña con algo pendiente también vuelve a preguntar** (como mucho una
   vez por minuto): es el momento típico después de pagar en otra pestaña o en la app de
   Mercado Pago. Por eso ya no hay un botón de "Actualizar estado" que competía con
   "Terminar el pago".
4. Un **reconciliador en segundo plano** (`SubscriptionReconciliationService`) repasa cada
   15 minutos las suscripciones que están en movimiento —pendientes recientes, cobros
   rechazados, renovaciones vencidas— y aplica lo que Mercado Pago diga. Una notificación
   perdida (topic sin habilitar, secreto rotado, deploy que se comió la entrega) se
   resuelve sola dentro de ese intervalo en vez de convertirse en un ticket.

> Ojo con el punto 4: el reconciliador sólo mira filas que tengan el `preapproval_id`
> guardado. Todo checkout que abre lo tiene —se guarda antes del redirect— así que la red
> cubre todo lo que se abre hoy. Lo que queda afuera son las filas viejas creadas por el
> link compartido del plan, de cuando existía ese camino: no tienen id, y sólo se pueden
> vincular buscando por el mail del pagador (la sincronización lo intenta).

### 3.1. Cuando igual queda en "pendiente": `GET /api/subscription/diagnostics`

Todas las formas de romper esto terminan en el mismo síntoma —una suscripción que se queda
en "pendiente"— y desde afuera son indistinguibles: la URL apunta a otro lado, falta un
topic, el secreto no es el de este webhook, el pagador nunca volvió. Peor: **una
notificación rechazada por firma no llega a escribir ningún evento**, porque primero hay
que verificarla, así que "no llega nada" y "llega todo y rebota" se ven igual.

Ese endpoint (sólo para la cuenta admin) pone las dos mitades juntas:

| Campo | Para qué |
| --- | --- |
| `webhookSecretConfigured`, `accessTokenConfigured`, `usingTestCredentials` | Si falta algo de esto, no hay nada más que investigar. |
| `webhookPath` | La ruta exacta que hay que tener cargada en el panel. |
| `backUrl`, `backUrlIsPublic`, `checkoutReturnUrl` | Si el pagador vuelve o no a `/suscripcion` después de pagar. |
| `notificationsReceived` / `Accepted` / `Rejected` + `recent` | **Lo que de verdad llegó** desde que arrancó la instancia, con el motivo de cada rechazo. |
| `findings` | El diagnóstico ya escrito: qué está mal y por qué importa. |

Leerlo en orden resuelve casi todo:

- `notificationsReceived: 0` → **no está llegando nada**. La URL del panel no apunta a esta
  API (el caso del dominio del frontend, arriba), o el topic no está tildado.
- `received > 0` pero `accepted: 0` → **llegan y rebotan**: el `WebhookSecret` no es el de
  esta integración. Los de prueba y producción son distintos.
- `accepted > 0` → el webhook anda; el problema está en otro lado (mirá "Actividad de la
  cuenta" en `/suscripcion`).

Es memoria del proceso, no auditoría: se reinicia en cada deploy y es por instancia. El
registro que sí persiste es la tabla de eventos, que sólo guarda lo que pasó la firma.

### 4. Ajustes

Todo en `backend\appsettings.json`, bajo `MercadoPago`. Como variable de entorno (Railway)
cada nivel se separa con doble guion bajo: `MercadoPago__Plan__TransactionAmountArs`.

El plan va agrupado bajo `MercadoPago:Plan`. Moneda (`ARS`), ciclo (mensual) y unidad de
la prueba (días) son fijos; sólo se configuran los dos números:

| Clave | Default | Para qué sirve |
| --- | --- | --- |
| `Plan:TransactionAmountArs` | `7800` | Precio mensual en pesos. |
| `Plan:TrialFrequencyDays` | `7` | Días de prueba gratis. |

Se leen al abrir cada checkout: cambiarlos **no toca las suscripciones que ya existen**,
cuyas condiciones Mercado Pago congeló al crearlas. Las claves viejas (`TransactionAmount`,
`TrialFrequency`, …) ya no se leen; si quedó alguna cargada, el backend lo avisa al arrancar.

El resto de las claves, directo bajo `MercadoPago`:

| Clave | Default | Para qué sirve |
| --- | --- | --- |
| `FailedPaymentGraceDays` | `3` | Días de acceso tras un cobro rechazado, mientras Mercado Pago reintenta. |
| `BackUrl` | `http://localhost:5173` | **En producción tiene que ser el origen real del sitio** (`https://vistazo.app`). Mercado Pago rechaza un `back_url` que apunte a localhost, así que con el default el pagador termina en mercadopago.com y nunca vuelve a `/suscripcion` — con lo cual la re-consulta inmediata post-pago no corre. El backend lo avisa al arrancar. |
| `TestPayerEmail` | *(vacío)* | **Solo para pruebas.** Manda este mail como `payer_email` en vez del que escribió la persona, que es la única forma de ejercitar el checkout contra un vendedor de prueba (ver arriba). Mientras está puesto la pantalla no pregunta ningún mail y lo escrito no se guarda en la cuenta. **En producción tiene que estar vacío**: si no, todos los checkouts se abren a nombre de esa persona. |
| `ReconcileIntervalMinutes` | `15` | Cada cuánto corre el reconciliador. `0` lo apaga. |
| `PendingCheckoutHours` | `48` | Cuánto tiempo un checkout sin terminar se sigue ofreciendo para retomar (y se sigue consultando). Después se da por abandonado. |
| `ManageUrl` | `https://www.mercadopago.com.ar/subscriptions` | Adónde manda "Cambiar la tarjeta". Mercado Pago **no tiene API** para reemplazar la tarjeta de un preapproval existente: se hace desde la cuenta del pagador, así que la app linkea en vez de fingir un formulario que no puede guardar. |

### 5. Qué puede hacer el usuario en `/suscripcion`

La pantalla está organizada alrededor de una sola pregunta —*¿qué va a pasar con mi plata
y cuándo?*— porque es a lo que se entra. Arriba de todo, un panel dice el estado, qué
significa, **qué sigue** y el botón que lo cambia; recién después vienen los datos, el
historial de cobros y la auditoría.

| Acción | Endpoint | Qué hace de verdad |
| --- | --- | --- |
| Terminar un pago a medias | — (link guardado) | Vuelve al mismo `init_point`. Abrir un checkout nuevo estando uno pendiente **no crea otro**: se retoma, porque dos suscripciones autorizables son dos cobros mensuales. |
| Elegir la cuenta de Mercado Pago (primera compra) | `POST /api/subscription/checkout` con `payerEmail` | Sin mail guardado, el botón de la tarjeta del plan pide el mail de la cuenta de Mercado Pago antes de abrir nada. Se guarda en la cuenta cuando Mercado Pago acepta el checkout, y desde entonces la compra va directo. |
| Cambiar la cuenta de Mercado Pago | `POST /api/subscription/checkout` con otro `payerEmail` | Cancela en Mercado Pago el checkout sin terminar y abre uno nuevo a nombre de ese mail. No se ofrece con un cobro en curso. |
| Sincronizar | `POST /api/subscription/sync` | Relee el preapproval, sus cobros y el `status_detail` del pago que no cerró. Lo dispara la pantalla sola (al volver del checkout, al abrirla y al volver a la pestaña), no un botón. |
| Cancelar renovación | `POST /api/subscription/cancel` | Cancela en Mercado Pago. **El acceso NO se corta**: se conserva hasta el final del período pago. |
| Reanudar | `POST /api/subscription/resume` | Vuelve a poner en marcha una suscripción pausada. La app no ofrece pausar, pero el pagador puede hacerlo desde su propia cuenta de Mercado Pago, y quien quedó pausado necesita una forma de volver. |
| Cambiar la tarjeta | — (link externo) | Mercado Pago no expone API para reemplazar la tarjeta de un preapproval existente; se linkea a la cuenta del pagador. |

Dos detalles que valen por sí solos:

- **Cancelar durante la prueba gratis dice explícitamente que no se cobra nada**, y no es
  una promesa de marketing: el motor de Mercado Pago es el que agenda el primer débito, así
  que si el preapproval ya no existe cuando llega la fecha, el cobro **no se intenta**. El
  backend decide eso (`CancellationOutcome.NothingWillBeCharged`) mirando el estado que
  Mercado Pago acaba de confirmar, no lo que el usuario clickeó.
- **Un pago pendiente dice por qué.** `status_detail` se traduce a una frase accionable
  ("tu banco pide una confirmación extra", "la tarjeta no tenía saldo suficiente", "Mercado
  Pago lo está procesando, hasta 2 días hábiles"). Un código que no conocemos cae en un
  texto genérico — nunca se muestra el código crudo.
- **"Pendiente" se reserva para cuando hay plata en juego.** Adentro, `pendiente` cubre dos
  situaciones opuestas: un cobro que Mercado Pago está procesando, y un checkout que
  alguien abrió y cerró sin pagar. Decirle "Pendiente de pago" al segundo lo preocupa por
  algo que nunca ocurrió, y era lo que pasaba con sólo entrar y salir del checkout. La
  diferencia la marca `paymentInProgress` (`SubscriptionAccessEvaluator.HasPaymentInFlight`):
  hay cobro en curso sólo si Mercado Pago reportó uno que todavía va a algún lado. Una
  tarjeta rechazada **no** cuenta —el intento terminó y no se cobró nada, así que
  corresponde ofrecer reintentar, no prometer que Pro se prende solo— y un `status_detail`
  que no conocemos sí cuenta, porque equivocarse para el lado de "lo estamos siguiendo" es
  mucho más barato. Se aplica en los tres lugares que muestran estado:

  | | Cobro en proceso | Checkout sin terminar |
  | --- | --- | --- |
  | Panel de `/suscripcion` | "Procesando el pago", en ámbar | "Pago sin terminar", neutro, y **dice que no se cobró nada** |
  | Chip del menú de cuenta / mobile | "Procesando el pago" | "Sin suscripción" (`GetVisibleState` no lo reporta como pendiente) |
  | Acciones | Terminar el pago | Terminar el pago, con la cuenta de Mercado Pago a la vista y "Cambiar" · "Descartar este intento" como link. La tarjeta del plan **no** se muestra: su "Empezar" haría lo mismo que "Terminar el pago" con otro nombre |

  Las dos siguen ofreciendo retomar el checkout guardado, y si alguien pagó y todavía no
  nos enteramos, la pantalla vuelve a preguntarle a Mercado Pago sola.

Qué botones existen lo decide el **backend** (`overview.actions`), no la pantalla: si no,
las reglas se separan entre el shell de escritorio y el móvil, y la UI termina ofreciendo
una acción que la API contesta con un 409.

### 6. Anti-abuso del trial

La semana gratis se otorga una sola vez, y se controla por tres vías a la vez (en
`backend\appsettings.json`, sección `TrialGuard`):

| Regla | Default | Nota |
| --- | --- | --- |
| Por cuenta de Google | siempre activa | Exacta, pero crear otra cuenta es gratis. |
| Por IP (`LockByIp`) | `true` | Es la que corta el "me deslogueo y entro con otro Gmail". |
| Por dispositivo (`LockByDevice`) | `true` | Id aleatorio en `localStorage`; se pierde si borran datos del sitio. |
| Por red /24 (`LockBySubnet`) | `false` | **Dejalo apagado** salvo que sepas lo que hacés: las redes móviles argentinas meten miles de clientes distintos detrás del mismo rango (CGNAT) y bloquearías gente que nunca usó el trial. |
| Por país (`AllowedCountries`) | `[]` | Ej. `["AR"]`. Solo se aplica cuando el país es **conocido de verdad** (headers de CDN, con `TrustProxyHeaders: true`); nunca se adivina por geolocalización de IP, que un VPN tumba. |

Las IPs y los ids de dispositivo se guardan **hasheados con sal**: la tabla solo necesita
responder "¿ya lo vi?", nunca "¿quién era?".

**Cuándo se quema y cuándo se devuelve.** La semana se marca como usada al **abrir** el
checkout, no al convertir — así abandonar el pago a mitad de camino no deja la oferta
disponible para siempre. La excepción es cancelar un checkout que Mercado Pago **nunca
llegó a autorizar**: ahí se devuelve, porque esa persona no usó ni un día y "Cancelar" es
su única salida de un pago del que se arrepintió. No abre un agujero: sigue habiendo
exactamente una semana gratis por cuenta cuando finalmente se suscriba, y el registro de
la semana que sí se usó nunca se toca.

> `TrustProxyHeaders` viene en `false`. Prendelo **solo** cuando la app esté detrás de un
> proxy/CDN que reescriba `X-Forwarded-For`: si no, cualquiera manda ese header y se
> regala un trial nuevo.

### 7. Botones de desarrollo (solo localhost)

Arriba a la derecha aparecen dos switches que **no existen fuera de localhost**:

- **IA activada / desactivada** — con la IA apagada, importar un chat no dispara ninguna
  llamada a Gemini. Sirve para iterar sobre la app sin quemar tokens sin querer. Queda
  guardado entre recargas.
- **Activar / desactivar suscripción** — crea (o borra) una suscripción Pro simulada para
  ver la experiencia VIP sin pagar. No es un flag de frontend: es una fila real marcada
  con `IsDevSimulated`, así que atraviesa el mismo gate de Pro que un cliente que pagó.

El endpoint que respalda el segundo exige **dos** condiciones: entorno `Development` **y**
que la request venga de loopback. Un build de producción mal configurado sigue sin regalar
Pro por internet.

### 8. Producción: el hosting necesita fallback a `index.html`

`/suscripcion` es una ruta que solo existe del lado del cliente (no hay un servidor atrás
que la sirva) — en desarrollo, Vite ya resuelve esto solo. En producción, el hosting tiene
que estar configurado para devolver `index.html` ante **cualquier** ruta que no sea un
archivo real (lo que en Netlify es un `_redirects` con `/* /index.html 200`, en Vercel un
rewrite, en Nginx un `try_files ... /index.html`). Sin eso, entrar directo a
`/suscripcion` — o refrescar estando ahí — da un 404 del servidor en vez de la página.
Lo mismo vale para `/ayuda` y `/terminos`.

## Ayuda y reportes de problemas

Al pie de `/suscripcion` hay una línea chica, "¿Tuviste algún problema? Contanos", que lleva
a `/ayuda`. No está en ningún menú a propósito. La página pide sesión y tiene un formulario:
mail de contacto (arranca con el de Google, se puede cambiar), tema y descripción. Junto con
eso se guardan el navegador, el tamaño de pantalla y el estado de la suscripción en ese
momento.

Los reportes **no se mandan por mail**: quedan en la tabla `SupportReports` y se leen en el
panel admin, sección **Reportes** (`/admin/reportes`), donde se marcan resueltos o se
reabren. Mientras haya alguno sin resolver, aparece también en **Urgencias**.

**Código de seguimiento.** Cada reporte recibe un código de 6 caracteres, como `K7M2QX`. Quien lo
manda lo ve en la pantalla de confirmación —no sale ningún mail, así que es lo que se lleva—, y en
el panel aparece como `Código K7M2QX`, también en el asunto del mail de respuesta.

El código es **aleatorio y sin orden** a propósito: un "ticket 5" le avisa a quien lo lee que es
la quinta persona que escribe, y un número que sube de a uno se puede adivinar. El patrón
(`TicketCodes`) son 27 símbolos: dígitos del 2 al 9 y consonantes, sin vocales, así que ningún
código puede formar una palabra, y sin `0 O 1 I L`, que se confunden al leerlos en un celular o
dictarlos. Son unos 387 millones de combinaciones. Que no se repitan lo garantiza un índice único
en la base: si dos reportes sortean el mismo código, el segundo vuelve a sortear.

**Topes por cuenta**, validados en el backend (`SupportReportService`): **2 reportes por día y 5
por semana**, contados sobre ventanas móviles de 24 horas y de 7 días, no sobre días de
calendario. Al llegar a uno, el reporte no se guarda y la respuesta es un 429 con el código del
reporte que la cuenta ya tiene (el abierto más reciente, o el más reciente si están todos
resueltos) y un texto que dice que se está monitoreando. Debajo de eso, la ruta tiene un limitador de 20 pedidos por hora
por cuenta, válidos o no, solo como red de seguridad contra un script.

## Términos y condiciones

El texto vive en `frontend\src\copy\termsText.ts` (incluye la Política de Privacidad) y se
puede releer siempre en `/terminos`, enlazado desde el pie en desktop y desde el menú en el
teléfono. Una cuenta con sesión que no los aceptó ve un cartel corto que no se cierra:
acepta o cierra la sesión. El texto completo no se muestra hasta que toca "Ver términos y
condiciones", y se despliega en el mismo cartel. La aceptación se guarda una sola vez
(`Users.TermsVersion` y `Users.TermsAcceptedAtUtc`) y se ve en la ficha de la cuenta en el
panel.

**No hay nada obligatorio para completar.** El contacto de los términos es la página de
ayuda, no un mail: así no hay ninguna dirección publicada. Solo `TERMS_OWNER`, en ese mismo
archivo, admite dos datos opcionales:

| Campo | Qué va |
| --- | --- |
| `name` | Opcional. Nombre y apellido del titular. Vacío, el texto no lo menciona. |
| `cuit` | Opcional. CUIT del titular. Vacío, el texto no lo menciona. |

La página de ayuda pide sesión, y el cartel de términos no se muestra encima de `/ayuda` ni de
`/terminos`: quien todavía no aceptó (o los está rechazando) llega igual al formulario, que es
el único canal de contacto que nombran los términos. Es también por donde pide que le borren
sus datos.

Con `name` y `cuit` vacíos (el valor por defecto) el texto dice que los datos del titular se
informan a las autoridades y a quien acredite un interés legítimo. Los términos siguen
siendo un contrato válido igual, pero identificar al proveedor es una obligación de la
normativa de defensa del consumidor (Ley 24.240 y la Resolución 104/2005, de comercio
electrónico), así que dejarlos vacíos es un riesgo regulatorio —un reclamo ante Defensa del
Consumidor— y deja menos firme la cláusula que limita tu responsabilidad. Nunca se publica un
domicilio particular; si algún día hace falta una dirección física, lo usual es un domicilio
comercial (oficina virtual).

**Para cambiar los términos**, editar el texto y, en el mismo cambio, la fecha
`TERMS_VERSION` de `frontend\src\lib\terms.ts`. Con eso cada cuenta los vuelve a aceptar
una vez. Sin cambiar la fecha, nadie los vuelve a ver, y las aceptaciones guardadas quedan
apuntando a un texto distinto del que se muestra.

## Levantar el backend

```powershell
cd backend
dotnet run
```

La API queda disponible en:

- `http://localhost:5175`

## Levantar el frontend

```powershell
cd frontend
npm install
npm run dev
```

La app queda disponible en:

- `https://localhost:5173` si existe un certificado local (ver abajo)
- `http://localhost:5173` si no

### HTTPS local (opcional, recomendado)

Sin esto la app funciona igual, pero Chrome muestra un aviso de "autocompletado
deshabilitado" en el Payment Brick porque el check de autofill de pagos exige `https://`
literal (a diferencia de casi todo lo demás, no le alcanza con que `localhost` cuente
como "contexto seguro"). Es solo estético — la tarjeta la sigue manejando el iframe de
Mercado Pago, que ya es HTTPS — y en producción con un dominio real desaparece solo.

Para sacarlo también en local:

```powershell
winget install -e --id FiloSottile.mkcert
mkcert -install
cd frontend
mkdir .cert
mkcert -key-file .cert/localhost-key.pem -cert-file .cert/localhost-cert.pem localhost 127.0.0.1 ::1
```

`vite.config.ts` detecta esos archivos solos y sirve HTTPS si existen — no hace falta
tocar nada más. `.cert/` está en `.gitignore`: el certificado es local a cada máquina, no
se comparte. `mkcert -install` pide confirmar un diálogo de seguridad de Windows (instala
una autoridad certificadora local) — es un paso que solo un humano puede aceptar.

## Cómo entrar con el usuario VIP

1. En `backend\appsettings.Development.json`, poné tu correo real de Google en `AdminSeed:Email`.
2. Iniciá backend y frontend.
3. Abrí `http://localhost:5173`.
4. Tocá **Sign in with Google / Entrá con Google**.
5. Elegí esa misma cuenta de Google.
6. El backend la registrará o actualizará y le asignará el rol **admin** con suscripción VIP activa.

## Qué implementa esta base

- Login con Google validado en backend
- Persistencia de usuario y análisis, con deduplicación por hash del chat (re-subir el mismo `.txt` actualiza la fila existente en vez de duplicarla)
- Borrado de un análisis guardado (`DELETE /api/analyses/{id}`), con confirmación, desde el historial de los dos shells. El id de otra cuenta responde 404 igual que uno inexistente: la respuesta nunca confirma que exista algo ajeno
- Usuario admin/VIP configurable por email
- Parser local de `.txt` y `.zip` exportados por WhatsApp, que excluye los marcadores automáticos de WhatsApp (`<Media omitted>`, `<This message was edited>`, etc.) de las estadísticas de texto
- Dashboard con 12 métricas gratis y 13 VIP (intercaladas, sin catalogar a las gratuitas como "gratis"), cada una con gráfico (barras, dona, heatmap horario/anual, radar, calendario de rachas, timeline o nube de palabras) y una vista de detalle paginada por integrante
- El botón "Ver más" (desglose por integrante) es una función VIP para **todas** las métricas, incluidas las gratuitas — solo la vista básica de cada tarjeta depende de si esa métrica en particular es gratis o VIP
- Gating VIP real: los datos bloqueados nunca se calculan hacia el estado de React ni al DOM (no es un blur solo de CSS); al desbloquear VIP se recalcula localmente con los mensajes ya parseados
- Suscripciones con Mercado Pago de punta a punta: un `preapproval` por pagador con `external_reference` propio, trial de 1 semana, cobro mensual recurrente, webhooks con firma verificada (incluido el topic `payment`), reconciliador en segundo plano para las notificaciones que se pierden, cancelar / pausar / reanudar, historial de pagos con el motivo real de cada rechazo y auditoría de eventos
- `/suscripcion`: ruta propia (no un modal), con diseño más formal separado del resto de la app — estado del plan, selector de plan desplegable con precio/beneficios/trial, historial de pagos y de suscripciones, y actividad de la cuenta. Se llega ahí desde el menú de la cuenta (**Gestionar suscripción**)
- "Desbloquear VIP" en cualquier tarjeta bloqueada abre un **popover** con el plan y el formulario de tarjeta directo (sin el desplegable del plan, que solo tiene sentido en `/suscripcion`) — comprar no saca al usuario de donde estaba

## Qué no está implementado todavía

- **El cobro real todavía no se puede completar**: `POST /preapproval` con `card_token_id`
  devuelve 404 del lado de Mercado Pago con las credenciales de test — ver la sección de
  Mercado Pago más arriba para la repro exacta y qué probar para destrabarlo
- Más métricas con IA (Análisis de Sentimiento, Lector de Mentes) — la integración con
  Google AI Studio ya está, falta definir el prompt de cada una en
  `backend\Services\AiMetricPrompts.cs` y sumarlas a `aiMetricIds` en `frontend\src\lib\metrics.ts`
- Reintentar una métrica de IA fallida desde un análisis abierto del historial: hace falta
  volver a subir el chat, porque los mensajes crudos nunca se guardan del lado del navegador
- Stripe / PayPal para el mercado internacional (Mercado Pago ya está; estos quedarían para cobrar en USD)
- Aviso por email antes del primer cobro al terminar el trial y cuando una tarjeta es rechazada (hoy el estado se ve solo dentro de la app)
- OCR y fuentes de datos fuera de WhatsApp
- "El Viajero del Tiempo" (necesita metadata de "responder a" que no existe en el `.txt`/`.zip` exportado)
- Exportación HD como PDF real (por ahora es un candidato a implementarse vía impresión del navegador)
