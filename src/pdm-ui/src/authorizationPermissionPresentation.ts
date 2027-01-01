import type { PermissionDefinition } from './types'
import { presentBudgetPermission } from './authorizationBudgetPresentation'
import { presentNameplatePermission } from './authorizationNameplatePresentation'
import { workbenchViewPermissionDescription } from './authorizationNavigation'

// 只改变显示和搜索。权限编码、敏感标记、授权范围和依赖仍使用目录定义。
type Wording = readonly [name: string, description: string]
const wording: Record<string, Wording> = {
  'work-hours.report.view': ['查看本公司全员工时明细与汇总', '查看当前公司每位员工的工时明细和汇总。代更正工时需另有管理权限。'],

  'project.budget.reserve': ['查看风险预留并参与预算维护', '显示预算中的风险预留行。调整预留金额还须相应金额编辑权和项目业务操作权。'],
  'project.budget.bonus-rate.edit': ['调整项目奖金计提比例', '影响按项目结算额估算的奖金，已冻结的奖金按冻结记录处理。奖金分配、审批、发放分别授权。'],
  'project.plan-template.manage': ['维护共用项目计划模板', '在计划模板管理中查看和维护系统及个人模板。此权限不授予在项目中生成或编辑计划的资格。'],
  'project.contact.edit': ['编辑客户、收发货与销售联系人', '可维护客户联系人、收发货资料和销售、售前分工。需要信息页签及项目业务操作，分工变更会影响可见范围。'],
  'project.view': ['查看项目清单及基本信息', '在授权范围内查找项目号、项目名称等基本信息。图档、预算和各业务页面另行授权。'],
  'project.create': ['直接创建主项目', '通过主项目创建入口建立项目。通过申请建项时使用立项审批流程。'],
  'project.application.submit': ['发起、撤回立项及补交合同', '填写和提交本人申请、上传售前资料、撤回待审申请，或补齐本人特殊立项的合同。发起和补合同无需预算权限，查看和修改立项预算分别授权。'],
  'project.application.approve': ['审批立项并创建主项目', '审核本公司其他人提交的申请，可退回修改或批准建项。本人提交的申请不能自行批准或退回。建项后分配执行事业部另行授权。'],
  'project.child.create': ['在现有项目下创建子项目', '在获授权的项目下新增子项目，主项目和子项目的分配权限分别核对。'],
  'project.staffing.manage': ['配置主项目经理、协同经理及主设计', '仅在授权范围内配置已分配执行事业部的主项目。主项目经理、协同经理和主设计须为项目所属公司的启用账号。协同经理仅凭当前项目经理分工可改协同名单和主设计。更换他人须有公司或管理单位范围授权，本人转交另需转让权限。'],
  'project.designer.assign': ['分配设计人员', '在授权范围内分配项目设计人员，须有项目写入权限且主项目已分配执行事业部。'],
  'project.content.view': ['读取项目业务内容（通用前置）', '各业务功能共用的读取条件。打开具体页签、查看明细和下载文件还须满足相应权限。'],
  'project.content.reset': ['重置项目内容及恢复快照', '须有项目写入权限，重置前确认项目号和原因。包含子项目时逐项目核验授权。快照保留 30 天，恢复前须确认项目没有新增内容。'],

  'document.lock.request-release': ['催办并申请释放图档编辑权', '向占用人发起催办或释放申请。强制释放和紧急接管分别授权。'],
  'document.lock.force-release': ['强制释放超时的图档编辑权', '编辑超时并满足释放条件后，说明原因并释放占用。在线紧急接管另行授权。'],

  'bom.edit': ['维护 BOM 表头料号与关联数据', '维护 BOM 关联配置及表头料号。一级料号申请和重试需另行授权。标准件、非标件和电气件的行级操作按对应明细权限校验。'],

  'validation-plan.edit': ['编制验证计划及处理指定审核', '维护项目验证计划，按节点资格参与验证计划审核。检查项库维护与导出打印另行授权。'],
  'validation-plan.export': ['导出或打印项目验证计划', '从质量页签输出验证计划，需要通用项目导出权限。'],

  'drawing-review.annotate': ['添加和处理审图批注', '在有权查看的审图任务中记录、处理批注。签署审核结论另行授权。'],
  'drawing-review.decide': ['签署独立二维审图结论', '处理分配给本人的独立二维图纸审核，自审须另获授权。发布包中的逐图确认使用发布节点审批权限。'],

  'approval.decide': ['办理通用业务审批节点', '办理验证计划等业务审批，审批奖金还需奖金审批权限。兼容已有的料号与发布审批授权，仍需匹配实际项目和本人节点。费用审批另行授权。'],
  'approval.emergency-substitute': ['紧急代办当前审批节点', '需有本项目代批权限、满足该流程的代批名单并填写原因。旧流程未设置名单时仅按代批权限及原有业务条件校验。'],

  'program-template.approve': ['最终批准程序模板', '进入程序模板终审候选池，处理已通过组织审核的模板。资格按有效授权确定。'],

  'settings.organization.manage': ['维护公司、组织及负责人', '维护组织和人员归属、负责人等信息。组织调整会改变审批人、工时与报表范围。删除部门另行授权。'],
  'settings.folder.manage': ['维护项目文件夹模板和默认授权', '配置项目文件目录模板及默认访问规则。具体项目的目录权限另行核对。'],
  'settings.storage.manage': ['维护系统配置、审批流程和奖金规则', '维护系统接口（含料品对账和采购采集）、编号、设备类型、存储位置、审批流程、钉钉接入和项目奖金规则等系统设置。'],

  'system.role.view': ['查看角色、人员授权及权限检查', '查阅角色模板和当前公司人员授权，核对某人对指定项目的授权结果。'],
  'system.role.edit': ['修改共用角色模板及人员授权', '可修改跨公司复用的角色模板和当前公司指定授权。改模板会影响所有使用该角色的人员。'],

  'audit.view': ['查阅全局操作审计记录', '查看审计记录中的操作者、业务对象、时间和操作详情，按可访问的数据范围核对。'],

  'project.record.manage': ['', '在获授权项目中维护项目业务记录，历史审计日志单独控制。'],
  'project.opl.manage': ['管理项目全部 OPL（历史授权）', '历史授权项。查看、新建、编辑和完成 OPL 问题分别按对应权限校验。'],

  'drawing-review.task.override': ['处理原本分配给他人的审图任务', '允许在已获授权的项目范围内接管他人任务。签署审核结论、审核本人图纸须另核。'],

  'material.application.manage-others': ['管理他人提交的料号申请', '可在业务规则允许时管理他人申请，批准与退回须经实际审批节点校验。'],

  'work-hours.manage.company': ['代管全公司人员工时', '范围为当前公司人员，含未分配部门的人员。可发送补填提醒、代更正工时、按日期调整应填工时或暂停提醒。'],
  'work-hours.manage.department': ['代管授权部门及下级工时', '范围为本人所属、负责（含协同负责）或另行获授权的部门及其下级部门。可发送补填提醒、代更正工时、按日期调整应填工时或暂停提醒。'],
  'work-hours.roster.manage': ['将部门工时代管扩大到事业部', '须同时授予「代管授权部门及下级工时」才生效。将本人所属部门的工时处理范围扩大到所属事业部及其下级部门，可提醒补填、代更正、调整应填工时或暂停提醒。'],

  'workbench.all': ['使用全部视角并扩大工作台项目范围', '可切换全部岗位视角。在默认或事业部视角中可显示超出本人分工或所管单位的已授权项目。公司项目报表另行授权。'],

  'project.staffing.replace-self': ['', '仅现任主项目经理将本人职责转交给执行事业部内的其他人员时使用。还须有该主项目的人员配置和写入权限。'],
  'project.phase-owners.manage': ['分配项目阶段负责人', '为获授权项目分配阶段负责人，须有项目写入权限且主项目已分配执行事业部。无需分配设计人员权限。'],
  'project.staffing.child.assign': ['分配子项目负责人', '须有该子项目的写入权限。可从项目所属公司的启用账号中选择负责人，授权对该子项目生效。'],
  'project.staffing.custom.assign': ['分配自定义岗位', '在项目信息中分配自定义岗位人员，须有信息页签和项目写入权限。岗位配置决定分工是否覆盖子项目。'],

  'release.mechanical': ['允许发布标准件和非标件 BOM', '标准件、非标件发布的额外条件。发布包创建、编辑及提交按各自权限校验。'],

  'stock.synchronize': ['立即同步常备物料库存', '手动触发常备物料同步，须能查看常备物料。日常自动同步设置单独控制。'],

  'reporting.project.view': ['查看部门项目报表', '按本人管理的部门和下级统计，未管理部门时取主部门及下级。须有项目清单及内容权限，未分配执行单位的主项目不计入部门报表。'],
  'reporting.company.view': ['将项目报表扩大到本公司', '与查看项目报表同时生效，覆盖当前公司内有权读取的项目，包括未分配执行单位的项目。金额仍按财务权限显示。'],

  'drawing-review.self-review': ['允许例外审核本人图纸', '具备独立审图权限且符合任务条件时，可例外审核本人生成的图纸版本。'],
  'drawing-review.manage': ['管理他人的独立审图任务', '允许管理其他人员的图纸审核任务，处理结论与接管按相应授权校验。'],

  'notifications.business.receive': ['接收业务消息与待办提醒', '控制一般业务消息与提醒。流程分配给本人的当前审批单可直接在我的待办中查看和审批，办结后失效。'],

  'system.client-logs.view': ['查看和下载客户端诊断日志', '查看并下载当前公司的客户端诊断日志。电脑绑定、解绑及强制下线由登录安全权限控制。'],
  'system.login-policy.manage': ['维护登录策略及跨公司设备与会话', '维护全局登录安全策略，可跨公司绑定或解绑人员电脑、强制结束登录会话。'],
  'system.platform.manage': ['允许切换到所有启用公司', '在主公司取得本权限后，可进入全部已启用公司。业务操作仍按当前公司及项目权限判断。'],

  'project.staffing.candidate': ['标记设计人员候选资格', '在人员目录中标记设计人员候选资格。保存分工时还会核对账号是否启用及公司归属。'],

  'document.archive.submit': ['提交项目图档存档批次', '控制项目存档提交环节，单项图档登记、签出、存档和目录访问另行核对。'],

  'folder.view': ['项目目录默认浏览', '决定目录默认浏览能力，实际访问还需目录配置及相应业务查看权限。'],
  'folder.download': ['项目目录默认下载', '作为目录层面的下载条件之一，实际下载还需通用下载、具体文件权限及目标目录授权。'],
  'folder.upload': ['项目目录默认上传', '作为目标目录上传的默认权限。文件上传还需对应业务操作和写入权限。'],
  'folder.edit': ['项目目录默认编辑', '作为目标目录编辑的默认权限。对文件或图档的具体操作另行授权。'],
  'folder.manage': ['管理项目内的目录授权', '配置指定项目目录的访问权，可能影响多人的访问。共用目录模板另行维护。'],

  'project.bonus.history.view': ['查看项目全员奖金分配历史', '可查阅项目历史版本中的分配、评分、审批及发放信息，范围超过本人奖金明细。'],

  'stock.view': ['查看常备物料及库存规划', '查看常备物料和库存规划，维护规划、立即同步、接收低库存提醒分别控制。'],
  'stock.low-inventory.notify': ['接收常备物料低库存提醒', '需要查看常备物料及接收业务消息和待办，两者均须生效。'],

  'project.content.write': ['允许项目写入（通用前置）', '多种提交、编辑和审批操作共用。补选后，同一范围内已勾选的其他操作也可能生效。'],
  'project.content.download': ['允许项目资料下载（通用前置）', '文件、OPL 附件、备件图纸等下载共用，具体还需相应下载及目录权限。'],
  'project.content.export': ['允许项目数据导出（通用前置）', '用于 BOM、验证计划和单据等输出。还需具体导出或归档权限。'],
  'project.content.print': ['允许项目资料打印（通用权限）', '控制获授权项目的打印能力，具体页面可能另需打印或导出授权。包装标签另行管理。'],
  'project.plan.create': ['', '在获授权的项目中生成计划草稿并管理本人的个人模板。重新生成已有草稿还须有编辑计划权限，提交审批另行授权。'],
  'project.plan.update': ['编辑计划内容及节假日', '调整任务、排期、阶段配置和项目假期。同步子计划时逐个核对目标项目权限。'],
  'project.plan.delete': ['清空当前项目计划', '清空符合条件的项目计划，影响整份计划及相关任务。'],
  'project.plan.baseline': ['', '旧版操作已停用。首版和变更草稿分别使用对应的基线提交权限。'],
  'project.plan.submit': ['', '提交草稿并冻结首版基线，计划立即生效。'],
  'project.plan.progress': ['', '在计划或项目日历中填报已生效任务的实际日期和完成进度。任务责任人也须有该项目的进度权限。'],
  'project.plan.stage': ['调整项目执行状态', '在项目设置暂停、取消、终止或恢复项目，适用于尚未建立或生效计划的项目。'],
  'project.plan.reuse': ['', '将同一主项目下的子计划复制到其他子项目。主项目、来源和所有目标均须有复用权限。目标新建须有创建权限，覆盖须有编辑权限。'],
  'project.plan.schedule': ['', '用于通过接口补充阶段排期。现行计划页面不提供单独入口，修改已有任务排期需编辑计划权限。'],
  'project.plan.change': ['', '针对当前计划提出变更申请，审批和后续完成分开控制。'],
  'project.plan.change-complete': ['', '提交本人创建的变更草稿，冻结新基线并生效。'],
  'project.plan.change-abandon': ['', '终止尚未完成的计划变更，须满足当前变更状态限制。'],
  'project.plan.view': ['查看计划内容及版本', '读取计划、组合视图和历史版本，进入页面还需计划页签。'],
  'project.file.view': ['浏览项目文件与在线预览', '在允许访问的目录内查看文件列表和预览。下载原件另行授权。'],
  'project.file.create': ['', '在允许的父目录中创建子文件夹。'],
  'project.file.edit': ['', '修改项目文件夹信息，移动与删除另行授权。'],
  'project.file.move': ['', '调整文件夹所在层级，须同时核对来源和目标目录。'],
  'project.file.delete': ['', '删除满足条件的项目文件夹。文件回收和恢复按独立操作处理。'],
  'project.file.electrical-drawing.upload': ['上传电气图纸', '在获授权的主项目电气图纸目录上传文件，同时按该目录的查看及上传权限校验。'],
  'project.file.upload': ['向项目目录上传文件', '向获准的目标目录上传项目资料，须有文件页签、目录权限和项目写入。'],
  'project.file.download': ['下载文件页签中的原件', '下载获准目录内的项目文件，另需通用项目下载。在线预览单独控制。'],
  'project.file.rename': ['', '更改项目文件的显示名称，需相应目录编辑权。'],
  'project.file.description': ['', '维护项目文件的文字说明，文件名由重命名权限控制。'],
  'project.file.relocate': ['', '将文件移至另一目录，须核对来源和目标目录。'],
  'project.file.recycle': ['', '将可移除的项目文件放入回收站，受控图档使用单独的回收规则。'],
  'project.file.restore': ['', '恢复回收站中的项目文件，须满足目标目录及文件状态要求。'],
  'project.opl.view': ['查看项目 OPL 问题清单', '打开 OPL 页签后查看项目问题。附件下载和问题处理另行授权。'],
  'project.opl.create': ['', '登记新问题和附件，需 OPL 页签、查看 OPL 及项目写入。'],
  'project.opl.edit': ['', '维护已登记问题和处理信息，完成、关闭及作废分别核对。'],
  'project.opl.complete': ['', '按问题状态提交完成，质量问题关闭还需质量关闭权限。'],
  'project.opl.download': ['', '将问题附件下载到本地，另需通用项目下载。预览按查看规则处理。'],

  'document.register': ['', '在获准项目内登记新图档。存档提交还需对应的存档及项目权限。'],
  'document.checkout': ['', '申请受控图档编辑权，受版本、占用和流程状态限制。'],
  'document.archive': ['', '提交图档版本，需满足编辑权、归属项目及存档提交条件。'],
  'document.restore': ['', '使用所选历史版本进行恢复，影响项目当前图档版本。'],
  'document.view': ['', '查看受控图档与版本列表，图档页面另需查看图档页签。'],

  'release.create': ['', '从获授权的项目资料建立发布草稿。标准件、非标件还需专业发布权限。'],
  'release.edit': ['', '修改尚可编辑的发布草稿，审批中的发布包受状态限制。'],
  'release.delete': ['', '删除符合条件的发布草稿，已发布记录另按流程管理。'],
  'release.submit': ['', '将备妥的发布包送至审批流程，需核对专业权限和节点资格。'],
  'release.withdraw': ['', '在允许撤回的阶段撤回已提交的发布包，保留相关业务记录。'],
  'release.view': ['', '查看项目发布包、变更记录和流程进度。签批与逐图确认另行授权。'],
  'release.electrical.approve.supervisor': ['审核本人待办的电气 BOM', '仅可在我的待办中查看本单电气清单并通过或退回。主管本人提交时，由其他符合条件的同岗人员中任一人审核，提交人不能自审。'],
  'release.electrical.approve.final': ['终审本人待办的电气 BOM', '仅可在我的待办中查看本单电气清单并通过或退回。终审通过后进入发布流程。办理后不能再通过待办查看此单。'],
  'release.electrical.view': ['查看电气件 BOM 发布记录', '查看获授权项目的电气件长交期、正式及增补发布记录。机械、图纸、铭牌和审批权限另行授权。'],
  'release.electrical.create': ['新建电气件 BOM 发布草稿', '按当前项目的电气件 BOM 建立长交期、正式或增补发布草稿。'],
  'release.electrical.edit': ['编辑电气件 BOM 发布草稿', '修改尚未提交审批的电气件发布草稿，保留原发布类型。'],
  'release.electrical.submit': ['提交电气件 BOM 审批', '将电气件发布草稿送交既有审批流程。签批资格另行授权。'],
  'release.electrical.withdraw': ['撤回电气件 BOM 审批', '在流程允许时撤回电气件发布包并恢复草稿。'],
  'release.electrical.delete': ['删除电气件 BOM 发布草稿', '删除处于草稿状态的电气件发布包，保留已发布记录。'],

  'spare-parts.view': ['', '在当前公司及获准项目中浏览备件，售价、折算成本及图纸分别控制。'],
  'spare-parts.price.view': ['', '查看备件销售报价，折算成本单独授权。'],
  'spare-parts.maintain': ['', '手工建立或从 BOM 添加备件，调整备件与项目的关联资料。'],
  'spare-parts.categories.manage': ['', '维护当前公司的备件分类，须有备件查看权限。'],
  'spare-parts.cost.view': ['', '查看备件折算成本。浏览销售报价需另获售价查看权限。'],
  'spare-parts.pricing.manage': ['', '设置备件定价、调整售价并触发采购价同步，还需查看备件售价及折算成本。'],
  'spare-parts.drawing.view': ['', '只预览有权访问的备件图纸，下载原件另行授权。'],
  'spare-parts.drawing.download': ['', '下载可预览的备件图纸，另需通用项目下载。'],
  'spare-parts.export': ['', '导出备件及报价清单。价格和成本列应按相应数据权限显示。'],

  'purchase-analysis.view': ['', '查阅当前公司获授权项目的采购分析，无项目采购需要公司范围。价格另行授权。'],
  'purchase-analysis.cost.view': ['', '在分析中查看采购单价和金额，无项目采购需要公司范围。'],
  'purchase-analysis.export': ['', '导出获准的采购分析结果。金额字段应随价格查看权限控制。'],
  'purchase-analysis.synchronize': ['', '手动触发采购分析数据同步，刷新可供查询的采购记录。'],

  'production.tracking.view': ['', '查看已授权项目中发布后的执行与跟踪情况。'],
  'production.tracking.manage': ['', '将已授权项目的发布包转为线下执行，或恢复制造跟踪。'],
  'production.package.cancel': ['', '取消已授权发布包的剩余生产需求，保留已领用记录。'],
  'production.tracking.settings': ['', '设置当前公司新发布包是否默认启用制造跟踪，已有发布包保持原状态。'],
  'production.supply.view': ['', '查看授权项目的非标外协交期、催办和加工进度。'],
  'production.supply.follow': ['', '办理授权项目的非标外协跟单。调整承诺交期还需制造分配权限。'],
  'production.external.view': ['', '查看已授权项目外协批次和追溯信息。'],
  'production.self.board.view': ['', '查看授权项目的自制生产看板，产能数据另需产能权限。'],
  'production.self.view': ['', '查看已授权项目内部加工批次和追溯信息。'],
  'production.capacity.view': ['', '查看生产资源和产能分析，维护可用工时另行授权。'],
  'production.execution.view': ['', '查看生产执行进度，登记加工、质检和领料分别授权。'],
  'production.drawing.view': ['', '在线查看获授权项目的生产图纸资料，下载原件另行控制。'],
  'production.drawing.download': ['', '下载有权查看的生产图纸资料，按项目及实际资料范围核验。'],
  'production.labels.manage': ['打印、补打标签及配置公司打印设备', '在获授权的项目内打印、补打包装标签。授予公司范围后还可维护打印机及工作站账号。'],

  'project.quality.view': ['', '在 OPL 中查看质量原因、措施、验证与关闭状态。'],
  'project.quality.manage': ['', '登记根因、改善措施和责任信息，验证结论与关闭另行授权。'],
  'project.quality.verify': ['', '对项目改善措施填写验证结果，关闭质量问题另行授权。'],
  'project.quality.close': ['', '完成质量闭环，另需完成 OPL 权限并满足流程状态。'],
  'project.quality.reopen': ['', '将已关闭问题重新打开，需 OPL 编辑权限。'],
  'project.quality.void': ['', '将符合条件的问题标记作废，需 OPL 编辑权限。'],
  'project.summary.view': ['', '查阅所授权项目的总结及复盘内容。'],
  'project.summary.manage': ['', '编制项目总结并提交复核，复核和发布分别控制。'],

  'quality.summary.review': ['', '复核已提交的项目总结。发布已通过复核的总结需另获授权。'],

  'project.summary.publish': ['', '发布通过复核的项目总结，按项目及流程状态核验。'],
  'project.summary.adoption.confirm': ['', '确认所授权项目对已有经验的采纳情况。'],

  'quality.review.view': ['', '读取当前公司的问题汇总及趋势，具体问题另需明细权限。'],
  'quality.review.detail': ['', '查看当前公司的问题明细，进入来源项目还需项目权限。'],
  'quality.review.manage': ['', '整理公司质量问题主题，影响跨项目问题归类。'],
  'quality.improvement.manage': ['', '制定公司级改善计划，审批与执行分别授权。'],
  'quality.improvement.approve': ['', '审批报送的公司改善计划。制定、执行和验证改善措施分别授权。'],
  'quality.improvement.execute': ['', '填报所负责的公司改善措施及进度。'],
  'quality.improvement.verify': ['', '验证公司改善措施的实施成效。关闭改善计划另行授权。'],
  'quality.improvement.close': ['', '完成公司改善计划的关闭处理，须符合流程要求。'],
  'quality.experience.manage': ['', '将获准的公司经验整理并发布供业务使用。'],
  'quality.review.settings.manage': ['', '调整公司质量问题汇总规则，影响统计口径。'],
}

const bomActions: Record<string, Wording> = {
  create: ['新增', '在授权项目中新增物料行。'],
  update: ['编辑', '修改现有物料行。'],
  delete: ['删除', '删除所选明细，受版本和发布状态约束。'],
  restore: ['恢复', '恢复允许找回的明细。'],
  import: ['导入', '批量写入明细，还需新增、编辑、删除和查看权限。'],
  view: ['查看', '查看物料行，还需查看 BOM 页签。'],
  export: ['导出', '导出明细，还需通用项目导出权限。'],
}
for (const [kind, title] of Object.entries({ mechanical: '标准件及非标件', electrical: '电气件' })) {
  for (const [action, [verb, description]] of Object.entries(bomActions)) {
    wording[`bom.${kind}.row.${action}`] = [`${verb}${title} BOM 明细`, description]
  }
}

for (const [form, title] of Object.entries({
  'sample-demand': '样件需求计划', 'customer-change': '客户需求变更单',
  'pre-acceptance': '预验收单', 'final-acceptance': '终验收单',
})) {
  const acceptance = form.endsWith('-acceptance')
  wording[`project.file.${form}.view`] = ['', `查看项目文件中的${title}，须有文件页签权限。${acceptance ? '另需质量页签权限。' : ''}`]
  wording[`project.file.${form}.edit`] = ['', `编制和修改${title}，需要该单据查看及项目写入权限。`]
  wording[`project.file.${form}.archive`] = ['', `生成并归档${title}，须有编制、通用导出与文件上传权限。${acceptance ? '检验附件上传单独授权。' : ''}`]
}

// 业务入口及接口的组合校验只用于提示。它们可能由其他角色满足，不参与自动勾选或保存。
const additionalChecks: Record<string, string[]> = {
  'reporting.company.view': ['reporting.project.view'],
  'work-hours.roster.manage': ['work-hours.manage.department'],
  'project.staffing.replace-self': ['project.staffing.manage', 'project.content.write'],
  'project.phase-owners.manage': ['project.content.write'],
  'project.staffing.child.assign': ['project.content.write'],
  'project.staffing.custom.assign': ['project.tab.information.view', 'project.content.write'],
  'project.contact.edit': ['project.tab.information.view', 'project.content.write'],
  'project.file.upload': ['project.tab.files.view', 'project.content.write'],
  'project.file.download': ['project.tab.files.view', 'project.content.download'],
  'project.opl.download': ['project.tab.opl.view', 'project.content.download'],
  'document.view': ['project.tab.documents.view'],
}
for (const action of ['create', 'edit', 'complete']) {
  additionalChecks[`project.opl.${action}`] = ['project.tab.opl.view', 'project.content.write']
}
for (const kind of ['mechanical', 'electrical']) {
  additionalChecks[`bom.${kind}.row.export`] = ['project.tab.bom.view', 'project.content.export']
}

wording['bom.electrical.row.update'] = ['编辑电气件 BOM 明细', '在获授权项目维护电气件明细。发起或修改电气发布还须有对应的发布包操作权限。']
wording['bom.electrical.row.export'] = ['导出电气件 BOM 明细', '导出当前电气件清单及电气发布包中的冻结明细，另需通用项目导出权限。']

export function displayPrerequisites(permission: PermissionDefinition) {
  return [...new Set([...(permission.dependencies ?? []), ...(additionalChecks[permission.code] ?? [])])]
}

export function presentAuthorizationPermission(definition: PermissionDefinition) {
  const display = presentNameplatePermission(definition) ?? presentBudgetPermission(definition)
  const [name, text] = wording[definition.code] ?? []
  let description = text || workbenchViewPermissionDescription(definition.code) || display.description
  if (/^quality\.(incoming|assembly|inspection|pre-acceptance|final-acceptance)\.upload$/.test(definition.code)) {
    description = `向获准项目提交${definition.name.replace(/^上传/, '')}，还需质量页签及写入权限。验收单的编制和存档另行授权。`
  }
  return { ...display, name: name || display.name, description, catalogName: definition.name }
}
