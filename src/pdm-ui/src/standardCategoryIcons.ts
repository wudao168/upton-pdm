import {
  Antenna, Atom, Battery, Bluetooth, Bot, Box, Boxes, Cable, Camera, Circle, CircleDot,
  CircuitBoard, Cog, Component, Cone, Construction, Cpu, Cylinder, Disc, Drill, Droplet,
  EthernetPort, Eye, Factory, Fan, FlaskConical, Folder, FolderOpen, Gauge, Hammer, Hexagon,
  Layers, Lightbulb, LockKeyhole, Magnet, Microchip, Monitor, Move, Network, Package, PencilRuler,
  Pipette, Plug, Power, Radar, Radio, Router, Ruler, Scale, ScanLine, Settings, Shield, Square,
  Tags, Thermometer, Triangle, Truck, Usb, Waves, Wifi, Wind, Workflow, Wrench, Zap, createLucideIcon,
} from '@lucide/vue'
import { Tag } from './solidMenuIcons'

function industrialIcon(key: string, label: string, paths: string[]) {
  return { key, label, icon: createLucideIcon(key, paths.map(d => ['path', { d }])) }
}

export const standardCategoryIconGroups = [
  {
    label: '气动流体',
    options: [
      industrialIcon('pneumatic-cylinder', '气缸', [
        'M3 7h13v10H3zM8 7v10m0-5h13',
        'M5 7V4m8 3V4m8 6v4',
      ]),
      industrialIcon('solenoid-valve', '电磁阀', [
        'M2 14h3m14 0h3M5 9v10l14-10v10z',
        'M12 14V7M9 3h6v4H9z',
      ]),
      industrialIcon('ball-valve', '球阀', [
        'M2 14h5m10 0h5M4 11v6m16-6v6',
        'M12 9a5 5 0 1 0 0 10 5 5 0 1 0 0-10Zm0 0V5h5',
      ]),
      industrialIcon('check-valve', '单向阀', [
        'M2 12h5m9 0h6M7 7l8 5-8 5zM16 7v10',
      ]),
      industrialIcon('vacuum-suction-cup', '真空吸盘', [
        'M10 3h4v6h-4z',
        'M10 9c0 4-4 5-6 10h16c-2-5-6-6-6-10M5 21h14',
      ]),
      industrialIcon('air-filter-regulator', '空气过滤减压阀', [
        'M3 8h4m10 0h4M7 5h10v6H7zM9 11v5l3 4 3-4v-5',
        'M10 3h4m-3 11h2m-1 6v1',
      ]),
      industrialIcon('vacuum-pump', '真空泵', [
        'M2 12h3m14 0h3M12 5a7 7 0 1 0 0 14 7 7 0 1 0 0-14Z',
        'm15 9-6 3 6 3zM8 22h8',
      ]),
      industrialIcon('centrifugal-pump', '离心泵', [
        'M11 5h10v4h-5a7 7 0 1 1-5-4Zm0 5a2 2 0 1 0 0 4 2 2 0 1 0 0-4Z',
        'M6 21h11m-9-3-1 3m7-3 1 3',
      ]),
      industrialIcon('hydraulic-pump', '液压泵', [
        'M5 6h14v12H5zM2 12h3m14 0h3M8 6V3m8 15v3',
        'M10 9l5 3-5 3z',
      ]),
      { key: 'fan', label: '叶轮／风扇', icon: Fan },
      { key: 'wind', label: '气流', icon: Wind },
      { key: 'gauge', label: '压力表', icon: Gauge },
      { key: 'pipette', label: '移液管', icon: Pipette },
      { key: 'droplet', label: '液滴', icon: Droplet },
      { key: 'waves', label: '波纹', icon: Waves },
    ],
  },
  {
    label: '机械工装',
    options: [
      industrialIcon('electric-motor', '电机', [
        'M4 7h11a3 3 0 0 1 3 3v4a3 3 0 0 1-3 3H4zM2 9h2m-2 6h2m14-3h4',
        'M7 10h7m-7 4h7m-8 3-1 3m10-3 1 3',
      ]),
      industrialIcon('servo-motor', '伺服电机', [
        'M5 7h14v13H5zM9 7V4h6v3M19 9h3m-3 3h3M2 13h3',
        'M12 10a3 3 0 1 0 0 6 3 3 0 0 0 0-6Z',
      ]),
      industrialIcon('gear-reducer', '减速机', [
        'M5 7h10l4 4v6H5zM2 12h3m14 2h3M7 17v3m10-3v3',
        'M9 10a2 2 0 1 0 0 4 2 2 0 1 0 0-4ZM15 12h.01',
      ]),
      industrialIcon('linear-guide', '直线导轨', [
        'M2 10h6m8 0h6M2 14h6m8 0h6M8 7h8v10H8z',
        'M11 12h2',
      ]),
      industrialIcon('ball-screw', '滚珠丝杠', [
        'M2 12h20M8 7h8v10H8z',
        'M6 8l-4 8m20-8-4 8M11 9l2 6',
      ]),
      industrialIcon('shaft-coupling', '联轴器', [
        'M2 12h4m12 0h4M6 7h5v10H6zM13 7h5v10h-5z',
        'M8.5 10h.01m7 4h.01',
      ]),
      industrialIcon('timing-belt', '同步带', [
        'M7 7l10-2a5 5 0 0 1 2 10L8 17A5 5 0 0 1 7 7Z',
        'M7.5 12h.01m10.5-2h.01',
      ]),
      { key: 'cog', label: '齿轮', icon: Cog },
      { key: 'settings', label: '机械设置', icon: Settings },
      { key: 'wrench', label: '扳手', icon: Wrench },
      { key: 'hammer', label: '锤子', icon: Hammer },
      { key: 'drill', label: '电钻', icon: Drill },
      { key: 'ruler', label: '直尺', icon: Ruler },
      { key: 'pencil-ruler', label: '制图工具', icon: PencilRuler },
      { key: 'hexagon', label: '六角件', icon: Hexagon },
      { key: 'circle', label: '圆形', icon: Circle },
      { key: 'disc', label: '圆盘', icon: Disc },
      { key: 'circle-dot', label: '定位圆点', icon: CircleDot },
      { key: 'cylinder', label: '圆柱件', icon: Cylinder },
      { key: 'cone', label: '锥形件', icon: Cone },
      { key: 'triangle', label: '三角件', icon: Triangle },
      { key: 'square', label: '方形件', icon: Square },
      { key: 'move', label: '多轴移动', icon: Move },
      { key: 'magnet', label: '磁铁', icon: Magnet },
    ],
  },
  {
    label: '电气通信',
    options: [
      { key: 'monitor', label: '监控屏幕', icon: Monitor },
      industrialIcon('hmi-panel', '人机界面', [
        'M2 5h20v14H2zM5 8h14v8H5z',
        'm8 13 2-2 2 2 3-3',
      ]),
      industrialIcon('control-cabinet', '控制柜', [
        'M5 3h14v18H5zm0 12h14M8 8h.01m3.99 0h.01m3.99 0h.01M15 11v2',
        'M8 21v1m8-1v1',
      ]),
      { key: 'zap', label: '电气闪电', icon: Zap },
      { key: 'plug', label: '插头', icon: Plug },
      { key: 'cable', label: '电缆', icon: Cable },
      { key: 'battery', label: '电池', icon: Battery },
      { key: 'power', label: '电源开关', icon: Power },
      { key: 'cpu', label: '处理器', icon: Cpu },
      { key: 'circuit-board', label: '电路板', icon: CircuitBoard },
      { key: 'microchip', label: '芯片', icon: Microchip },
      { key: 'radio', label: '无线电', icon: Radio },
      { key: 'wifi', label: '无线网络', icon: Wifi },
      { key: 'network', label: '网络连接', icon: Network },
      { key: 'antenna', label: '天线', icon: Antenna },
      { key: 'router', label: '路由器', icon: Router },
      { key: 'ethernet-port', label: '网络接口', icon: EthernetPort },
      { key: 'usb', label: 'USB 接口', icon: Usb },
      { key: 'bluetooth', label: '蓝牙', icon: Bluetooth },
    ],
  },
  {
    label: '检测计量',
    options: [
      industrialIcon('measuring-instrument', '检测仪器', [
        'M3 5h18v14H3zM6 8h7v6H6z',
        'M6 17h5m5-4h3m-1.5-1.5v3M17 8h1',
      ]),
      industrialIcon('laser-sensor', '激光传感器', [
        'M3 8h8v8H3zm8 4h10m-2-2 2 2-2 2',
        'M6 16v3m2-8h.01',
      ]),
      industrialIcon('safety-light-curtain', '安全光栅', [
        'M3 4h3v16H3zM18 4h3v16h-3z',
        'M9 7h6m-6 5h6m-6 5h6',
      ]),
      { key: 'scan-line', label: '扫描线', icon: ScanLine },
      { key: 'radar', label: '雷达', icon: Radar },
      { key: 'camera', label: '相机', icon: Camera },
      { key: 'eye', label: '视觉检测', icon: Eye },
      { key: 'lightbulb', label: '照明', icon: Lightbulb },
      { key: 'flask-conical', label: '试验烧瓶', icon: FlaskConical },
      { key: 'thermometer', label: '温度计', icon: Thermometer },
      { key: 'scale', label: '计量称重', icon: Scale },
      { key: 'atom', label: '原子', icon: Atom },
    ],
  },
  {
    label: '自动化制造',
    options: [
      industrialIcon('industrial-robot-arm', '工业机器人机械臂', [
        'M3 21h12M6 21v-3a3 3 0 0 1 6 0v3m-4-6 2-7m2 8 3-7m0-5h4v3h-4m4 0 2 3-2 3',
        'M12 3a3 3 0 1 0 0 6 3 3 0 0 0 0-6Z',
      ]),
      industrialIcon('pneumatic-gripper', '夹爪', [
        'M8 3h8v4H8zM12 7v3m-5 0h10',
        'M7 10l-3 3v5l3 3 3-3m7-8 3 3v5l-3 3-3-3',
      ]),
      industrialIcon('conveyor-belt', '输送机', [
        'M5 9h14a3 3 0 0 1 0 6H5a3 3 0 0 1 0-6zM5 15l-2 5m16-5 2 5',
        'M6 12h.01m5.99 0h.01m5.99 0h.01',
      ]),
      industrialIcon('industrial-press', '压机', [
        'M4 21V4h16v17M2 21h20M4 17h16',
        'M9 4v5h6V4m-3 5v4m-4 0h8',
      ]),
      { key: 'bot', label: '机器人', icon: Bot },
      { key: 'factory', label: '工厂', icon: Factory },
      { key: 'construction', label: '施工护栏', icon: Construction },
      { key: 'shield', label: '防护盾', icon: Shield },
      { key: 'lock-keyhole', label: '锁具', icon: LockKeyhole },
      { key: 'workflow', label: '流程节点', icon: Workflow },
    ],
  },
  {
    label: '材料与物流',
    options: [
      industrialIcon('storage-tank', '储罐', [
        'M6 18V7a4 4 0 0 1 4-4h4a4 4 0 0 1 4 4v11c0 2-12 2-12 0Zm6-15V1M7 20v2m10-2v2',
        'M6 12c2 1 4 1 6 0s4-1 6 0',
      ]),
      industrialIcon('pressure-vessel', '压力容器', [
        'M8 7h8a5 5 0 0 1 0 10H8A5 5 0 0 1 8 7Zm0 10-2 4m10-4 2 4',
        'M12 7V4m-2 0h4M3 12H1m20 0h2',
      ]),
      industrialIcon('industrial-bin', '周转容器', [
        'M3 6h18v4H3zM4 10l2 9h12l2-9',
        'M9 14h6',
      ]),
      industrialIcon('material-hopper', '料斗', [
        'M3 4h18M4 4l5 9v5l6 2v-7l5-9M7 9h10',
      ]),
      { key: 'tag', label: '默认标签', icon: Tag },
      { key: 'tags', label: '双标签', icon: Tags },
      { key: 'folder', label: '文件夹', icon: Folder },
      { key: 'folder-open', label: '打开的文件夹', icon: FolderOpen },
      { key: 'box', label: '立方体', icon: Box },
      { key: 'boxes', label: '组合物料', icon: Boxes },
      { key: 'package', label: '包装箱', icon: Package },
      { key: 'component', label: '组件', icon: Component },
      { key: 'truck', label: '运输车', icon: Truck },
      { key: 'layers', label: '层叠件', icon: Layers },
    ],
  },
]

export const standardCategoryIcons = standardCategoryIconGroups.flatMap(group => group.options)
const iconByKey = new Map(standardCategoryIcons.map(option => [option.key, option]))
const defaultIcon = iconByKey.get('tag')!

const industryIconByName = new Map([
  ['气动标准件', 'wind'],
  ['真空元器件', 'fan'],
  ['管件接头类', 'cable'],
  ['机械标准件', 'cog'],
  ['机电标准件', 'zap'],
  ['传感器分类', 'radar'],
  ['连接通讯类', 'network'],
  ['细分通讯类', 'ethernet-port'],
  ['工业机器人', 'bot'],
  ['氦检元器件', 'flask-conical'],
  ['原材料', 'layers'],
  ['半成品', 'component'],
])

export function standardCategoryIcon(key?: string | null, categoryName?: string | null) {
  const suggestedKey = industryIconByName.get(categoryName?.trim() ?? '')
  return iconByKey.get(key ?? suggestedKey ?? '') ?? defaultIcon
}
