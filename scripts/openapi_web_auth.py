"""Torrentarr's intentional WebUI authentication API differences."""
from copy import deepcopy

OPERATIONS = {'/web/session': {'get': {'operationId': 'web_session',
                          'responses': {'200': {'content': {'application/json': {'schema': {'properties': {'authenticated': {'type': 'boolean'},
                                                                                                           'csrfToken': {'nullable': True,
                                                                                                                         'type': 'string'}},
                                                                                            'required': ['authenticated',
                                                                                                         'csrfToken'],
                                                                                            'type': 'object'}}},
                                                'description': 'Current browser session and antiforgery '
                                                               'status'}},
                          'security': [],
                          'summary': 'Current WebUI session and antiforgery token',
                          'tags': ['Auth']}},
 '/signin-oidc': {'post': {'description': 'HTTPS callback for authorization code flow. The provider '
                                          'sends the code and state using form_post.',
                           'operationId': 'web_oidc_callback_default',
                           'responses': {'302': {'description': 'Redirect to WebUI after successful '
                                                                'sign-in'},
                                         '400': {'description': 'OIDC validation failed'},
                                         '403': {'description': 'Required admin claim missing'}},
                           'security': [],
                           'summary': 'OIDC callback at the default WebUI.OIDC.CallbackPath',
                           'tags': ['Auth']}},
 '/web/logout': {'post': {'description': 'Ends the Torrentarr session and redirects to login. A '
                                         'cookie-authenticated request requires the X-CSRF-Token header '
                                         'from GET /web/session.',
                          'operationId': 'web_logout',
                          'responses': {'302': {'description': 'Redirect after sign-out'},
                                        '403': {'description': 'Invalid or missing antiforgery token'}},
                          'summary': 'WebUI logout',
                          'tags': ['Auth']}},
 '/web/token': {'get': {'operationId': 'web_token',
                        'responses': {'200': {'content': {'application/json': {'schema': {'additionalProperties': True,
                                                                                          'type': 'object'}}},
                                              'description': 'OK'},
                                      '401': {'$ref': '#/components/responses/Unauthorized'}},
                        'security': [{'bearerAuth': []}],
                        'summary': 'Current WebUI API token (requires explicit Bearer header)',
                        'tags': ['Auth']}}}


def apply(spec):
    paths = spec.setdefault("paths", {})
    for path, operations in OPERATIONS.items():
        if path == "/signin-oidc":
            paths.setdefault(path, {}).pop("get", None)
        paths.setdefault(path, {}).update(deepcopy(operations))
